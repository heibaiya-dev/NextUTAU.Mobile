using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.ViewModels;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;
using Expr = OpenUtau.Core.Format.Ustx;
using Icon = IconPacks.Avalonia.PhosphorIcons.PackIconPhosphorIconsKind;
using static OpenUtauMobile.NextTuning.TuningPanel;

namespace OpenUtauMobile.NextTuning;

/// <summary>可在触摸屏上调节的整数参数。</summary>
public sealed class TuningParameter(string label, int min, int max, int initial) : ViewModelBase
{
    public string Label => label;
    public double Minimum => min;
    public double Maximum => max;
    [Reactive] public double Value { get; set; } = initial;
    internal int Number => (int)Math.Clamp(Math.Round(Value), min, max);
    internal void Reset() => Value = initial;
}

/// <summary>同一面板内可选的调音方式。</summary>
public enum TuningMode { Pitch, Whisper, Vibrato, Portamento, FineTune, Ramp }

/// <summary>每个工具独立保留自己的滑杆、覆盖选项、可用状态和表情描述符。</summary>
public sealed record TuningOption(TuningMode Mode, string Title, Icon Icon, string Hint, TuningParameter[] Parameters,
    string Toggle = "", string Unavailable = "", UExpressionDescriptor? Descriptor = null)
{
    public bool IsPitch => Mode == TuningMode.Pitch;
    public bool Available => Unavailable.Length == 0;
    public bool HasToggle => Toggle.Length > 0;
}

/// <summary>一个调音面板只操作打开时的音符集；后台完成后重新检查工程版本与上下文。</summary>
public sealed class TuningPanelModel : PopupViewModelBase
{
    private readonly PianoRollViewModel _editor;
    private readonly UProject _project;
    private readonly UVoicePart _part;
    private readonly UTrack _track;
    private readonly IRenderer? _renderer;
    private readonly USinger? _singer;
    private readonly UNote[] _notes;
    private readonly DsConfig? _config;
    private readonly UExpressionDescriptor[] _whisper;
    private TuningOption _selected;
    private CancellationTokenSource? _active;
    private SmartPitch.Job? _previewJob;
    private int _previewIndex;
    private bool _settingPreset;

    public string Title => Text("智能调音", "Smart tuning");
    public string Scope { get; }
    public bool WholePart { get; }
    public string ConfirmLabel => Text("应用到整个片段", "Apply to the entire part");
    public string SeedLabel => Text("随机种子", "Seed");
    public string RandomLabel => Text("换一个种子", "Randomize seed");
    public string CorrectionLabel => Text("音准修正 · 减少漂移", "Pitch correction · reduce drift");
    public string ResetLabel => Text("恢复默认参数", "Reset parameters");
    public string GentleLabel => Text("轻柔", "Gentle");
    public string NaturalLabel => Text("自然", "Natural");
    public string StrongLabel => Text("有力", "Strong");
    public string PreviewLabel => Text("音高偏移预览", "Pitch deviation preview");
    public string NextLabel => Text("预览下一个音符", "Preview next note");
    [Reactive] public bool CanCycle { get; private set; }
    [Reactive] public SmartPitchPreview? Preview { get; private set; }
    [Reactive] public string PreviewNote { get; private set; } = string.Empty;
    [Reactive] public string PreviewPeak { get; private set; } = string.Empty;
    [Reactive] public string PlaybackHint { get; private set; } = string.Empty;
    [Reactive] public bool Gentle { get; private set; }
    [Reactive] public bool Natural { get; private set; }
    [Reactive] public bool Strong { get; private set; }
    public List<TuningOption> Options { get; } = [];
    public TuningOption Selected
    {
        get => _selected;
        set
        {
            if (value == null || value == _selected) return;
            this.RaiseAndSetIfChanged(ref _selected, value);
            Toggle = false;
            Error = string.Empty;
        }
    }
    [Reactive] public bool Toggle { get; set; }
    [Reactive] public bool Confirmed { get; set; }
    [Reactive] public bool Correction { get; set; } = true;
    [Reactive] public bool Busy { get; private set; }
    [Reactive] public double ProgressValue { get; private set; }
    [Reactive] public string Error { get; private set; } = string.Empty;
    [Reactive] public string Seed { get; set; } = SmartPitch.NewSeed().ToString(CultureInfo.InvariantCulture);

    public ReactiveCommand<Unit, Unit> ApplyCommand { get; }
    public ReactiveCommand<Unit, Unit> CloseCommand { get; }
    public ReactiveCommand<Unit, Unit> RollCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetCommand { get; }
    public ReactiveCommand<Unit, Unit> GentleCommand { get; }
    public ReactiveCommand<Unit, Unit> NaturalCommand { get; }
    public ReactiveCommand<Unit, Unit> StrongCommand { get; }
    public ReactiveCommand<Unit, Unit> NextCommand { get; }

    internal TuningPanelModel(PianoRollViewModel editor, UProject project, UVoicePart part, UTrack track,
        UNote[] notes, bool wholePart, DsConfig? config)
    {
        _editor = editor;
        _project = project;
        _part = part;
        _track = track;
        _renderer = track.RendererSettings?.Renderer;
        _singer = track.Singer;
        _notes = notes;
        _config = config;
        WholePart = wholePart;
        Confirmed = !wholePart;
        Scope = wholePart
            ? Text($"未选中音符 · 全片段 {notes.Length} 个音符", $"No selection · all {notes.Length} notes")
            : Text($"仅处理选中的 {notes.Length} 个音符", $"Selection only · {notes.Length} notes");
        UExpressionDescriptor? pitch = Supported(Expr.PITD);
        var defaults = SmartPitchSettings.Natural;
        Options.Add(new(TuningMode.Pitch, Text("智能音高线", "Smart pitch"), Icon.WaveSine,
            Text("按前后音符调整起音和收尾。跳过重叠音符，已有颤音不再叠加。",
                "Shape attacks and releases. Skips overlaps and preserves existing vibrato."),
            [new(Text("表现力 (%)", "Expression (%)"), 0, 100, defaults.Expression),
             new(Text("主颤音", "Main vibrato"), -100, 100, defaults.Vibrato1),
             new(Text("次颤音", "Secondary vibrato"), -100, 100, defaults.Vibrato2),
             new(Text("衔接力度", "Transition"), -100, 100, defaults.Transition)],
            Text("覆盖已有 PITD 曲线", "Replace existing PITD"),
            pitch == null ? Text("当前渲染器不支持 PITD，请检查音轨设置。", "PITD unavailable. Check your track settings.") :
            notes.Sum(n => Math.Max(0L, n.duration)) > 500_000 ? Text("音符总时长过长，请分批生成。", "Select a shorter passage.") : "", pitch));

        string[] keys = [Expr.VOIC, Expr.BREC, Expr.TENC, Expr.NORM, Expr.VOL];
        _whisper = [.. keys.Select(Supported).OfType<UExpressionDescriptor>()];
        string[] skipped = [.. keys.Except(_whisper.Select(d => d.abbr)).Select(key => key.ToUpperInvariant())];
        List<TuningParameter> whisperSettings = [new(Text("耳语强度 (%)", "Whisper strength (%)"), 1, 200, 100)];
        if (_whisper.Any(d => d.abbr == Expr.VOL)) whisperSettings.Add(new(Text("音量补偿 (VOL +)", "Volume boost (VOL +)"), 0, 100, 0));
        Options.Add(new(TuningMode.Whisper, Text("柔和耳语", "Soft whisper"), Icon.Wind,
            Text("100% 使用桌面配比：增加气声，减轻发声与张力。默认不增加音量。",
                "At 100%, use the desktop preset: more air, less voicing and tension. Volume boost is optional.") +
            (skipped.Length == 0 ? "" : Text("\n当前不支持：", "\nUnavailable: ") + string.Join(", ", skipped)),
            [.. whisperSettings], Unavailable: _whisper.Any(d => d.abbr != Expr.VOL) ? "" :
                Text("请先选择支持耳语参数的音源与渲染器。", "Choose a singer and renderer that support whisper controls.")));

        Options.Add(new(TuningMode.Vibrato, Text("长音颤音", "Long-note vibrato"), Icon.Waveform,
            Text("按实际时长筛选音符，保留原有淡入淡出。", "Filter by duration in milliseconds and preserve fades."),
            [new(Text("最短音符 (ms)", "Minimum note (ms)"), 0, 2000, 450), new(Text("尾部占比 (%)", "Tail length (%)"), 1, 100, 45),
             new(Text("深度 (音分)", "Depth (cents)"), 5, 200, 25), new(Text("周期 (ms)", "Period (ms)"), 50, 500, 173)],
            Text("覆盖已有颤音", "Replace existing vibrato")));
        Options.Add(new(TuningMode.Portamento, Text("连音滑音", "Legato slides"), Icon.Link,
            Text("替换紧接前一音符且音高不同的音头滑音，不移动音符。", "Shape the pitch bend between connected notes of different pitches."),
            [new(Text("提前 (ms)", "Lead (ms)"), 0, 300, 40), new(Text("延后 (ms)", "Tail (ms)"), 1, 300, 40)],
            Text("覆盖多点或自由滑音", "Replace custom bends")));
        Options.Add(new(TuningMode.FineTune, Text("音分微调", "Fine tuning"), Icon.ArrowsDownUp,
            Text("默认设为指定音分，设为 0 可还原。", "Set the note tuning in cents. Use zero to reset."),
            [new(Text("音分", "Cents"), -100, 100, 0)], Text("在原有微调上增减", "Adjust relative to current tuning")));

        string[] ramps = [Expr.DYN, Expr.PITD, Expr.BREC, Expr.VOIC, Expr.TENC, Expr.GENC, Expr.SHFC, Expr.GRWC,
            DiffSingerUtils.ENE, DiffSingerUtils.VELC];
        foreach (UExpressionDescriptor descriptor in ramps.Select(Supported).OfType<UExpressionDescriptor>())
        {
            int min = (int)Math.Ceiling(descriptor.min), max = (int)Math.Floor(descriptor.max);
            int baseline = Math.Clamp((int)descriptor.defaultValue, min, max);
            Options.Add(new(TuningMode.Ramp, descriptor.abbr.ToUpperInvariant() + Text(" · 曲线渐变", " · Curve ramp"), Icon.Pencil,
                Text("每段连续选区单独覆盖。起止相同可填充恒值，恢复默认参数可抹平曲线。",
                    "Replace each continuous span separately. Match both values for a flat line, or reset to clear the deviation."),
                [new(Text("起点", "Start"), min, max, baseline), new(Text("终点", "End"), min, max, baseline)], Descriptor: descriptor));
        }
        _selected = Options[0];
        GentleCommand = ReactiveCommand.Create(() => SetPreset(SmartPitchSettings.Gentle));
        NaturalCommand = ReactiveCommand.Create(() => SetPreset(SmartPitchSettings.Natural));
        StrongCommand = ReactiveCommand.Create(() => SetPreset(SmartPitchSettings.Strong));
        NextCommand = ReactiveCommand.Create(() =>
        {
            _previewIndex++;
            RefreshPreview();
        });
        foreach (var parameter in _selected.Parameters)
            parameter.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TuningParameter.Value)) RefreshPreview(); };
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Toggle)) _previewIndex = 0;
            if (e.PropertyName is nameof(Seed) or nameof(Correction) or nameof(Toggle) or nameof(Selected)) RefreshPreview();
        };
        RefreshPreview();
        CloseCommand = ReactiveCommand.Create(RequestBack);
        RollCommand = ReactiveCommand.Create(() => { Seed = SmartPitch.NewSeed().ToString(CultureInfo.InvariantCulture); });
        ResetCommand = ReactiveCommand.Create(() =>
        {
            if (Selected.IsPitch) SetPreset(SmartPitchSettings.Natural);
            else foreach (TuningParameter parameter in Selected.Parameters) parameter.Reset();
            Toggle = false;
            Correction = true;
            Error = string.Empty;
        });
        ApplyCommand = ReactiveCommand.CreateFromTask(ApplyAsync, this.WhenAnyValue(m => m.Selected, m => m.Confirmed, m => m.Busy,
            (option, confirmed, busy) => option.Available && confirmed && !busy));
    }

    private UExpressionDescriptor? Supported(string key) => SelectionTuning.Supported(_project, _track, key, _config);

    /// <summary>只调整声音参数，保留种子和覆盖选项。</summary>
    private void SetPreset(SmartPitchSettings preset)
    {
        if (!Selected.IsPitch || Busy) return;
        _settingPreset = true;
        var p = Selected.Parameters;
        p[0].Value = preset.Expression;
        p[1].Value = preset.Vibrato1;
        p[2].Value = preset.Vibrato2;
        p[3].Value = preset.Transition;
        _settingPreset = false;
        RefreshPreview();
    }

    private SmartPitchSettings? ReadPitch()
    {
        if (!int.TryParse(Seed?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seed)) return null;
        var p = Options[0].Parameters;
        return new SmartPitchSettings(p[0].Number, p[1].Number, p[2].Number, p[3].Number, seed, Correction, Toggle);
    }

    /// <summary>预览只计算当前展示的音符。反复拖动滑杆时复用面板原始快照。</summary>
    private void RefreshPreview()
    {
        if (_settingPreset || Busy || !Selected.IsPitch || !Selected.Available) return;
        Error = string.Empty;
        var settings = ReadPitch();
        var voice = settings == null ? null : settings with { Seed = null, PitchCorrection = true, ReplaceExisting = false };
        Gentle = voice == SmartPitchSettings.Gentle;
        Natural = voice == SmartPitchSettings.Natural;
        Strong = voice == SmartPitchSettings.Strong;
        if (settings == null)
        {
            Preview = null;
            CanCycle = false;
            PreviewNote = Text("请输入有效的随机种子。", "Enter a valid seed.");
            PreviewPeak = string.Empty;
            return;
        }
        _previewJob ??= SmartPitch.Prepare(_project, _part, _notes, settings);
        PlaybackHint = _previewJob.PlaybackHint switch
        {
            PitchPlaybackHint.Disconnected => Text("音高输出未接入 PITD，请检查表情图。", "Connect PITD to the pitch output to hear changes."),
            PitchPlaybackHint.Override => Text("此范围含 PITO，播放时可能优先使用覆盖音高。", "PITO may override PITD in this range."),
            _ => string.Empty
        };
        int count = _previewJob.PreviewCount(settings.ReplaceExisting);
        CanCycle = count > 1;
        if (_previewIndex >= count) _previewIndex = 0;
        Preview = _previewJob.Preview(settings, _previewIndex);
        if (Preview is not { } preview)
        {
            PreviewNote = _previewJob.PreviewCount(true) > 0
                ? Text("已有音高线。勾选覆盖可预览，点应用才会替换。", "Enable replacement to preview. Only Apply changes the curve.")
                : Text("请检查音符是否重叠或超出片段。", "Check for overlaps or notes outside the part.");
            PreviewPeak = string.Empty;
            return;
        }
        int index = preview.NoteIndex + 1;
        PreviewNote = preview.Excerpt ? Text($"第 {index} 个音符 · 起音", $"Note {index} · Attack")
            : Text($"第 {index} 个音符 · PITD", $"Note {index} · PITD");
        PreviewPeak = Text($"峰值 {preview.PeakCents} 音分", $"Peak {preview.PeakCents} cents");
    }

    private bool StillCurrent() => DocManager.Inst.Project == _project && _editor.EditingVoicePart == _part &&
        _project.parts.Contains(_part) && (uint)_part.trackNo < (uint)_project.tracks.Count && _project.tracks[_part.trackNo] == _track &&
        ReferenceEquals(_track.Singer, _singer) && _renderer == _track.RendererSettings?.Renderer &&
        !DocManager.Inst.HasOpenUndoGroup && !PianoRollViewModel.IsBatchEditRunning && _notes.All(_part.notes.Contains) &&
        (WholePart ? _editor.SelectedNotes.Count == 0 && _notes.Length == _part.notes.Count :
            new HashSet<UNote>(_notes).SetEquals(_editor.SelectedNotes));

    internal void CancelGeneration() => _active?.Cancel();

    /// <summary>退出、系统返回和取消都必须阻止异步任务继续提交。</summary>
    public override void RequestBack()
    {
        CancelGeneration();
        base.RequestBack();
    }

    private async Task ApplyAsync()
    {
        if (Busy || !Confirmed || !Selected.Available) return;
        using CancellationTokenSource cancel = new();
        _active = cancel;
        Error = string.Empty;
        ProgressValue = 0;
        Busy = true;
        try
        {
            string stale = Text("音轨或选区已变化，请重新打开调音面板。", "The track or selection changed. Reopen this panel.");
            TuningOption option = Selected;
            if (!StillCurrent() || option.Descriptor is { } d && !ReferenceEquals(d, Supported(d.abbr)) ||
                option.Mode == TuningMode.Whisper && _whisper.Any(exp => !ReferenceEquals(exp, Supported(exp.abbr))))
            {
                Error = stale;
                return;
            }
            DocRevision revision = DocManager.Inst.Revision;
            SelectionTuning edit = new(_project, _part, _track, _notes);
            int[] p = [.. option.Parameters.Select(a => a.Number)];
            string summary = Text($"已应用：{option.Title}", $"Applied: {option.Title}");
            switch (option.Mode)
            {
                case TuningMode.Pitch:
                    if (ReadPitch() is not { } settings)
                    {
                        Error = Text("种子须为 0–2147483647 的整数。", "Enter a whole number from 0 to 2147483647.");
                        return;
                    }
                    var job = _previewJob?.WithSettings(settings) ?? SmartPitch.Prepare(_project, _part, _notes, settings);
                    Progress<int> progress = new(value => { if (_active == cancel) ProgressValue = value; });
                    var pitch = await Task.Run(() => job.Generate(cancel.Token, progress), cancel.Token);
                    cancel.Token.ThrowIfCancellationRequested();
                    if (pitch.GeneratedNotes == 0)
                    {
                        Error = Text("没有可生成的音符。请检查重叠、表现力或覆盖选项。", "Nothing to generate. Check overlaps, expression and replacement settings.");
                        return;
                    }
                    if (revision != DocManager.Inst.Revision || !StillCurrent())
                    {
                        Error = stale;
                        return;
                    }
                    var result = pitch.Apply();
                    if (!result.Ok) Error = Text(result.Summary, "Could not apply pitch. Reopen this panel.");
                    else RaiseClose(Text(result.Summary, $"Pitch generated for {pitch.GeneratedNotes} notes, peak {pitch.PeakCents} cents, {pitch.SkippedNotes} skipped."));
                    return;
                case TuningMode.Whisper:
                    edit.Whisper(_whisper, p[0], p.Length > 1 ? p[1] : 0);
                    break;
                case TuningMode.Vibrato:
                    edit.Vibrato(p[0], p[1], p[2], p[3], Toggle);
                    break;
                case TuningMode.Portamento:
                    edit.Portamento(p[0], p[1], Toggle);
                    break;
                case TuningMode.FineTune:
                    edit.FineTune(p[0], Toggle);
                    break;
                case TuningMode.Ramp:
                    edit.Ramp(option.Descriptor!, p[0], p[1]);
                    break;
            }
            if (edit.Commit(DocManager.Inst)) RaiseClose(summary);
            else Error = Text("没有需要修改的音符，请检查范围和参数。", "No changes. Check the selection and parameters.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex, "调音失败：{Mode}", Selected.Mode);
            Error = Text("调音失败，请检查音轨设置和选区。", "Tuning failed. Check the track settings and selection.");
        }
        finally
        {
            _active = null;
            Busy = false;
        }
    }
}
