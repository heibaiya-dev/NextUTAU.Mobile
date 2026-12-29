using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Assistant.Agents;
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
public enum TuningMode { Pitch, Whisper, Vibrato, Portamento, FineTune, Ramp, Tension, Retake, Singing, LivePitch }

/// <summary>只有明确确认才返回 Live 请求。单独切换开关时不重写已保存的参数。</summary>
internal sealed record LivePitchChange(bool Enabled, SmartPitchSettings? Settings);

/// <summary>每个工具独立保留自己的滑杆、覆盖选项、可用状态和表情描述符。</summary>
public sealed record TuningOption(TuningMode Mode, string Title, Icon Icon, string Hint, TuningParameter[] Parameters,
    string Toggle = "", string Unavailable = "", UExpressionDescriptor? Descriptor = null)
{
    public bool IsPitch => Mode == TuningMode.Pitch;
    public bool IsLivePitch => Mode == TuningMode.LivePitch;
    public bool IsSinging => Mode == TuningMode.Singing;
    public bool IsOther => !IsPitch && !IsRetake && !IsLivePitch;
    public bool IsRetake => Mode == TuningMode.Retake;
    public bool IsTension => Mode == TuningMode.Tension;
    public bool HasPreview => IsPitch || IsTension || IsLivePitch;
    public string PreviewLabel => IsTension ? Text("张力曲线预览", "Tension preview") : Text("音高偏移预览", "Pitch deviation preview");
    public string NextLabel => IsTension ? Text("预览下一句", "Preview next phrase") : Text("预览下一个音符", "Preview next note");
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
    private readonly IReadOnlyList<PitchTakeInfo> _versions;
    private readonly DsConfig? _config;
    private readonly UExpressionDescriptor[] _whisper;
    private TuningOption _selected;
    private CancellationTokenSource? _active;
    private SmartPitch.Job? _previewJob;
    private SmartPitch.Job? _livePreviewJob;
    private SmartTension? _tensionJob;
    private int _previewIndex;
    private bool _settingPreset;
    private readonly bool _initialLiveEnabled;
    private readonly SmartPitchSettings _initialLiveSettings;

    public string Title => EditingLivePitch ? LiveSettingsLabel : Text("智能调音", "Smart tuning");
    public string LiveSettingsLabel => Text("自动音高设置", "Auto pitch settings");
    public string LiveOffLabel => Text("自动音高：关", "Auto pitch: off");
    public string LiveScope => string.IsNullOrWhiteSpace(_part.name) ? ConfirmLabel : Text($"整个片段 · {_part.name}", $"Entire part · {_part.name}");
    public string ApplyLiveLabel => !LiveEnabled && _initialLiveEnabled ? Text("关闭 Live", "Disable Live") :
        LiveEnabled && !_initialLiveEnabled ? Text("开启 Live", "Enable Live") : Text("应用 Live", "Apply Live");
    public bool ShowParameters => Selected.IsLivePitch ? EditingLivePitch : Selected.Available;
    [Reactive] public bool LiveEnabled { get; set; }
    [Reactive] public bool LiveCorrection { get; set; }
    [Reactive] public bool LiveChanged { get; private set; }
    [Reactive] public bool EditingLivePitch { get; private set; }
    public string Scope { get; }
    public bool WholePart { get; }
    public string ConfirmLabel => Text("应用到整个片段", "Apply to the entire part");
    public string SeedLabel => Text("随机种子", "Seed");
    public string RandomLabel => Text("换一个种子", "Randomize seed");
    public string NewTakeLabel => WholePart ? Text("生成新版本", "Create take") : Text("重录选区", "Retake selection");
    public string VersionLabel => Text("音高版本", "Pitch takes");
    public string SwitchLabel => Text("切换整段", "Use for part");
    public string UseSelectionLabel => Text("仅用在选区", "Use selection");
    public string DeleteLabel => Text("删除版本", "Delete take");
    public string VersionHint => Text("勾号标记当前版本。仅用在选区会另存为新版，选原曲线可恢复手绘音高。可撤销。",
        "A check marks the current take. Using a selection creates a new take. Original keeps your own edits. You can undo each change.");
    public string[] VersionLabels { get; }
    public bool HasVersions => _versions.Count > 1;
    public bool CanMergeSelection => !WholePart && _notes.Length <= SmartPitch.MaxNotes;
    [Reactive] public int VersionIndex { get; set; }
    public string CorrectionLabel => Text("音准修正 · 减少漂移", "Pitch correction · reduce drift");
    public string ResetLabel => Text("恢复默认参数", "Reset parameters");
    public string GentleLabel => Text("轻柔", "Gentle");
    public string NaturalLabel => Text("自然", "Natural");
    public string StrongLabel => Text("有力", "Strong");
    public string[] RetakeLabels { get; } = [Text("音高", "Pitch"), Text("音色", "Timbre"),
        Text("时值", "Timing"), Text("发音", "Pronunciation"), Text("重录全部", "Retake all")];
    [Reactive] public int RetakeIndex { get; set; }
    public string RetakeLabel => Text("AI 重录", "AI Retake");
    public string RetakeNotice => Text("点击重录会将音符和时长发给所选模型，发音及全部重录还会发送歌词和音素。可能产生模型费用。可一次撤销。",
        "Retaking sends notes and durations to this model. Pronunciation and Retake all also send lyrics and phonemes. Model fees may apply. Undo once per take.");
    [Reactive] public bool CanCycle { get; private set; }
    [Reactive] public SmartPitchPreview? Preview { get; private set; }
    [Reactive] public string PreviewNote { get; private set; } = string.Empty;
    [Reactive] public string PreviewPeak { get; private set; } = string.Empty;
    [Reactive] public string PlaybackHint { get; private set; } = string.Empty;
    [Reactive] public SingingSession? Singing { get; private set; }
    [Reactive] public bool SingingChanged { get; private set; }
    [Reactive] public bool Gentle { get; private set; }
    [Reactive] public bool Natural { get; private set; }
    [Reactive] public bool Strong { get; private set; }
    public List<TuningOption> Options { get; } = [];
    public TuningOption Selected
    {
        get => _selected;
        set
        {
            if (value == null || value == _selected || EditingLivePitch || LiveChanged) return;
            this.RaiseAndSetIfChanged(ref _selected, value);
            this.RaisePropertyChanged(nameof(ShowParameters));
            Toggle = false;
            Error = string.Empty;
            if (value.IsSinging && value.Available && Singing == null)
            {
                try
                {
                    Singing = new SingingSession(_project, _part, _notes, IsChinese);
                    Singing.Changed += UpdateSinging;
                    UpdateSinging();
                }
                catch (ArgumentException e)
                {
                    Error = Text(e.Message, "Choose non-overlapping notes in a part with pitch support.");
                }
            }
        }
    }
    private void UpdateSinging() => SingingChanged = Singing?.HasChanges == true;
    [Reactive] public bool Toggle { get; set; }
    [Reactive] public bool Confirmed { get; set; }
    [Reactive] public bool Correction { get; set; } = true;
    [Reactive] public bool Busy { get; private set; }
    [Reactive] public double ProgressValue { get; private set; }
    [Reactive] public string Error { get; private set; } = string.Empty;
    [Reactive] public string Seed { get; set; }

    public ReactiveCommand<Unit, Unit> ApplyCommand { get; }
    public ReactiveCommand<Unit, Unit> ApplyLiveCommand { get; }
    public ReactiveCommand<Unit, Unit> SwitchCommand { get; }
    public ReactiveCommand<Unit, Unit> UseSelectionCommand { get; }
    public ReactiveCommand<Unit, Unit> DeleteCommand { get; }
    public ReactiveCommand<Unit, Unit> CloseCommand { get; }
    public ReactiveCommand<Unit, Unit> RollCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetCommand { get; }
    public ReactiveCommand<Unit, Unit> GentleCommand { get; }
    public ReactiveCommand<Unit, Unit> NaturalCommand { get; }
    public ReactiveCommand<Unit, Unit> StrongCommand { get; }
    public ReactiveCommand<Unit, Unit> NextCommand { get; }

    internal TuningPanelModel(PianoRollViewModel editor, UProject project, UVoicePart part, UTrack track,
        UNote[] notes, bool wholePart, DsConfig? config, bool liveEnabled, SmartPitchSettings? liveSettings)
    {
        _initialLiveEnabled = LiveEnabled = liveEnabled;
        _initialLiveSettings = liveSettings ?? SmartPitchSettings.Natural;
        LiveCorrection = _initialLiveSettings.PitchCorrection;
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
        _versions = PitchTakes.List(part);
        VersionLabels = [.. _versions.Select(v => Text(v.Label(true), v.Label(false)) + (v.Active ? "  ✓" : ""))];
        VersionIndex = _versions.Select((v, i) => v.Active ? i : -1).FirstOrDefault(i => i >= 0);
        var changeable = this.WhenAnyValue(m => m.VersionIndex, m => m.Busy,
            (i, busy) => !busy && (uint)i < (uint)_versions.Count && !_versions[i].Active);
        SwitchCommand = ReactiveCommand.Create(() => ChangeVersion(false, false), changeable);
        UseSelectionCommand = ReactiveCommand.Create(() => ChangeVersion(true, false), changeable);
        DeleteCommand = ReactiveCommand.Create(() => ChangeVersion(false, true),
            this.WhenAnyValue(m => m.VersionIndex, m => m.Busy, (i, busy) => !busy && i > 0 && i < _versions.Count));
        Scope = wholePart
            ? Text($"未选中音符 · 全片段 {notes.Length} 个音符", $"No selection · all {notes.Length} notes")
            : Text($"仅处理选中的 {notes.Length} 个音符", $"Selection only · {notes.Length} notes");
        UExpressionDescriptor? pitch = Supported(Expr.PITD);
        var defaults = SmartPitch.DefaultsFor(part);
        Seed = defaults.Seed.GetValueOrDefault().ToString(CultureInfo.InvariantCulture);
        Correction = defaults.PitchCorrection;
        Options.Add(new(TuningMode.Pitch, Text("智能音高线", "Smart pitch"), Icon.WaveSine,
            liveEnabled ? Text("已带入 Live 参数。生成新版本不会修改 Live 设置或手绘音高。",
                "Using Live settings. Creating a take leaves Live settings and hand-drawn pitch intact.") :
            Text("新版本保留手绘音高和选区外的演唱。持音有足够空间时自动起颤，两个颤音滑杆都调到 −100 可关闭。",
                "New takes keep hand-drawn pitch and notes outside the selection. Vibrato needs room for a full cycle. Set both vibrato sliders to −100 to turn it off."),
            PitchParameters(defaults),
            Text("包含手绘音高的音符", "Include notes with hand-drawn pitch"),
            pitch == null ? Text("当前渲染器不支持 PITD，请检查音轨设置。", "PITD unavailable. Check your track settings.") :
            notes.Sum(n => Math.Max(0L, n.duration)) > 500_000 ? Text("音符总时长过长，请分批生成。", "Select a shorter passage.") : "", pitch));

        Options.Add(new(TuningMode.Singing, Text("演唱控制 · 音高锚点与风格", "Singing controls"), Icon.Waveform,
            Text("先选音符，再拖动锚点或二维面板。应用后切换版本、局部重录均保留控制。",
                "Select a note to edit pitch anchors and style. Your controls stay in place across takes."),
            [], Unavailable: notes.Sum(n => Math.Max(0L, n.duration)) > 500_000
                ? Text("选区过长，请分段编辑。", "Select a shorter passage.") : ""));
        var tension = Supported(Expr.TENC);
        var natural = SmartTensionSettings.Natural;
        Options.Add(new(TuningMode.Tension, Text("智能张力曲线", "Smart tension curve"), Icon.Waveform,
            Text("提高基础张力让声音更紧实，降低会更柔和。延音不重复起音，只写入 TENC。",
                "Raise base tension for a firmer voice or lower it for a softer voice. Ties stay connected. Only TENC changes."),
            [new(Text("整体强度 (%)", "Strength (%)"), 0, 100, natural.Strength),
             new(Text("基础张力", "Base tension"), -50, 50, natural.Bias),
             new(Text("起音力度 (%)", "Attack (%)"), 0, 100, natural.Attack),
             new(Text("收尾放松 (%)", "Relaxation (%)"), 0, 100, natural.Release)],
            Text("覆盖已有张力曲线", "Replace existing tension curves"),
            PitchCapabilities.UsesExternalResampler(track) ? Text(PitchCapabilities.ExternalHint,
                "This external resampler ignores tension. Choose Worldline or Hifisampler.") :
            tension == null ? Text("请先选择支持张力（TENC）的音源和渲染器。", "Choose a singer and renderer that support TENC.") :
            notes.Sum(n => Math.Max(0L, n.duration)) > 500_000 ? Text("音符总时长过长，请分批生成。", "Select a shorter passage.") : "", tension));

        var model = AgentModelCatalog.Selected;
        Options.Add(new(TuningMode.Retake, RetakeLabel, Icon.WaveSine,
            Text($"模型 {model?.Name}。时值调整音素入点，发音调整咬字和声库支持的读音。重录全部只处理目标范围内可用的维度。",
                $"Model {model?.Name}. Timing shifts phoneme onsets. Pronunciation adjusts articulation and available aliases. Retake all uses supported dimensions in this scope."),
            [new(Text("重录强度 (%)", "Retake strength (%)"), 1, 100, 70)],
            Text("允许替换所选维度的已有调校", "Replace edits in the chosen dimensions"),
            model?.IsValid == true ? "" : Text("请先在 Agent 中选择可用模型。", "Choose an available model in Agent first.")));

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
        // 长片段仍可切换或删除已存版本，只有重新计算时才需要缩小选区。
        if (notes.Length > SmartPitch.MaxNotes)
        {
            Options.RemoveRange(1, Options.Count - 1);
            Options[0] = Options[0] with { Unavailable = Text("可切换已存版本。重录时每次最多选择 1024 个音符。",
                "Saved takes are available. Select up to 1,024 notes to retake.") };
        }
        // Live 独立于选区、版本和生成上限。必须主动选中智能音高线才会准备一次性预览。
        if (liveSettings != null)
        {
            Options.Insert(0, new(TuningMode.LivePitch, "UTAU Live", Icon.WaveSine,
                Text("确认后整段生效，不生成新版本。当前音高版本优先，手绘音高会保留。钢琴卷帘显示最终音高。",
                    "Confirm to update the entire part without creating a take. The active take has priority. Hand-drawn edits are kept. The piano roll shows the final pitch."),
                PitchParameters(liveSettings)));
        }
        _selected = Options[0];
        GentleCommand = ReactiveCommand.Create(() => SetPreset(SmartPitchSettings.Gentle, SmartTensionSettings.Gentle));
        NaturalCommand = ReactiveCommand.Create(() => SetPreset(SmartPitchSettings.Natural, SmartTensionSettings.Natural));
        StrongCommand = ReactiveCommand.Create(() => SetPreset(SmartPitchSettings.Strong, SmartTensionSettings.Strong));
        NextCommand = ReactiveCommand.Create(() =>
        {
            _previewIndex++;
            RefreshPreview();
        });
        foreach (TuningParameter parameter in Options.Where(o => o.HasPreview).SelectMany(o => o.Parameters))
        {
            parameter.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(TuningParameter.Value)) return;
                if (Selected.IsLivePitch) RefreshLiveDraft();
                else RefreshPreview();
            };
        }
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LiveEnabled)) this.RaisePropertyChanged(nameof(ApplyLiveLabel));
            if (e.PropertyName is nameof(LiveEnabled) or nameof(LiveCorrection)) RefreshLiveDraft();
            if (e.PropertyName is nameof(Toggle) or nameof(Selected)) _previewIndex = 0;
            if (e.PropertyName is nameof(Seed) or nameof(Correction) or nameof(Toggle) or nameof(Selected)) RefreshPreview();
        };
        RefreshPreview();
        CloseCommand = ReactiveCommand.Create(RequestBack);
        RollCommand = ReactiveCommand.Create(() => { Seed = SmartPitch.NewSeed().ToString(CultureInfo.InvariantCulture); });
        ResetCommand = ReactiveCommand.Create(() =>
        {
            if (Selected.HasPreview) SetPreset(SmartPitchSettings.Natural, SmartTensionSettings.Natural);
            else foreach (TuningParameter parameter in Selected.Parameters) parameter.Reset();
            if (Selected.IsLivePitch)
            {
                LiveCorrection = SmartPitchSettings.Natural.PitchCorrection;
                return;
            }
            Toggle = false;
            Correction = true;
            Error = string.Empty;
        });
        ApplyLiveCommand = ReactiveCommand.Create(() =>
        {
            if (Busy || !Selected.IsLivePitch || !LiveChanged) return;
            RaiseClose(new LivePitchChange(LiveEnabled, EditingLivePitch && LiveEnabled ? ReadVoice() : null));
        }, this.WhenAnyValue(m => m.LiveChanged, m => m.Busy, (changed, busy) => changed && !busy));
        ApplyCommand = ReactiveCommand.CreateFromTask(ApplyAsync,
            this.WhenAnyValue(m => m.Selected, m => m.Confirmed, m => m.Busy, m => m.SingingChanged,
                (option, confirmed, busy, changed) => !option.IsLivePitch && option.Available && confirmed && !busy && (!option.IsSinging || changed)));
    }

    private UExpressionDescriptor? Supported(string key) => SelectionTuning.Supported(_project, _track, key, _config);

    /// <summary>进入同一弹窗内的整段设置页，沿用固定页脚，不嵌套弹窗。</summary>
    internal void OpenLiveSettings()
    {
        if (Busy || !Selected.IsLivePitch || !LiveEnabled) return;
        try
        {
            _livePreviewJob = ClassicLivePitch.PreparePreview(_project, _part);
        }
        catch (ArgumentException error)
        {
            Error = Text(error.Message, "Check your part and pitch settings.");
        }
        EditingLivePitch = true;
        this.RaisePropertyChanged(nameof(Title));
        this.RaisePropertyChanged(nameof(ShowParameters));
        RefreshLiveDraft();
    }

    /// <summary>智能音高与 Live 共用参数顺序，各自保留独立的编辑草稿。</summary>
    private static TuningParameter[] PitchParameters(SmartPitchSettings settings) =>
        [new(Text("演唱力度 (%)", "Expression (%)"), 0, 100, settings.Expression),
         new(Text("颤音深度", "Vibrato depth"), -100, 100, settings.Vibrato1),
         new(Text("尾颤加强", "Tail boost"), -100, 100, settings.Vibrato2),
         new(Text("起颤时机 (%) · 0 音头，100 关闭", "Vibrato start (%) · 0 at onset, 100 off"), 0, 100, settings.VibratoStart),
         new(Text("颤音周期 (ms)", "Vibrato period (ms)"), 100, 240, settings.VibratoPeriod),
         new(Text("换音速度", "Transition speed"), -100, 100, settings.Transition)];

    /// <summary>读取本页的演唱参数，只有生成独立版本时才另外读取种子和手绘保护。</summary>
    private SmartPitchSettings ReadVoice()
    {
        TuningParameter[] p = Selected.Parameters;
        return _initialLiveSettings with
        {
            Expression = p[0].Number,
            Vibrato1 = p[1].Number,
            Vibrato2 = p[2].Number,
            VibratoStart = p[3].Number,
            VibratoPeriod = p[4].Number,
            Transition = p[5].Number,
            PitchCorrection = Selected.IsLivePitch ? LiveCorrection : Correction,
        };
    }

    /// <summary>拖动只更新 Live 草稿和预设标记，不触发选区音高预览或生成。</summary>
    private void RefreshLiveDraft()
    {
        if (_settingPreset || !Selected.IsLivePitch) return;
        SmartPitchSettings settings = EditingLivePitch ? ReadVoice() : _initialLiveSettings;
        LiveChanged = LiveEnabled != _initialLiveEnabled || LiveEnabled && settings != _initialLiveSettings;
        if (EditingLivePitch) RefreshPreview();
    }

    /// <summary>预设高亮只比较声音参数，不改动任一工具的实际草稿。</summary>
    private void UpdatePitchPreset(SmartPitchSettings? settings)
    {
        SmartPitchSettings? voice = settings == null ? null : settings with { Seed = null, ReplaceExisting = false };
        Gentle = voice == SmartPitchSettings.Gentle;
        Natural = voice == SmartPitchSettings.Natural;
        Strong = voice == SmartPitchSettings.Strong;
    }

    /// <summary>只调整声音参数，保留种子和覆盖选项。</summary>
    private void SetPreset(SmartPitchSettings preset, SmartTensionSettings tension)
    {
        if (!Selected.HasPreview || Busy) return;
        _settingPreset = true;
        TuningParameter[] p = Selected.Parameters;
        bool isTension = Selected.Mode == TuningMode.Tension;
        p[0].Value = isTension ? tension.Strength : preset.Expression;
        p[1].Value = isTension ? tension.Bias : preset.Vibrato1;
        p[2].Value = isTension ? tension.Attack : preset.Vibrato2;
        if (isTension) p[3].Value = tension.Release;
        else
        {
            p[3].Value = preset.VibratoStart;
            p[4].Value = preset.VibratoPeriod;
            p[5].Value = preset.Transition;
            if (Selected.IsLivePitch) LiveCorrection = preset.PitchCorrection;
            else Correction = preset.PitchCorrection;
        }
        _settingPreset = false;
        if (Selected.IsLivePitch) RefreshLiveDraft();
        else RefreshPreview();
    }

    private SmartPitchSettings? ReadPitch()
    {
        if (!Selected.IsPitch || !int.TryParse(Seed?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seed)) return null;
        return ReadVoice() with { Seed = seed, ReplaceExisting = Toggle };
    }

    private SmartTensionSettings ReadTension()
    {
        var p = Selected.Parameters;
        return new SmartTensionSettings(p[0].Number, p[1].Number, p[2].Number, p[3].Number, Toggle);
    }

    /// <summary>按乐句预览张力，数值显示实际 TENC 范围。</summary>
    private void RefreshTension()
    {
        var settings = ReadTension();
        var preset = settings with { ReplaceExisting = false };
        Gentle = preset == SmartTensionSettings.Gentle;
        Natural = preset == SmartTensionSettings.Natural;
        Strong = preset == SmartTensionSettings.Strong;
        _tensionJob ??= new SmartTension(_project, _part, _notes);
        PlaybackHint = _tensionJob.DrivenByGraph ? Text("表情图正在控制张力，请检查 TENC 连接。", "Check the TENC routing in the expression graph.") : "";
        int count = _tensionJob.PreviewCount(Toggle);
        CanCycle = count > 1;
        if (_previewIndex >= count) _previewIndex = 0;
        var preview = _tensionJob.Preview(settings, _previewIndex);
        Preview = preview?.Plot;
        PreviewPeak = preview == null ? "" : $"TENC  {preview.Low} – {preview.High}";
        PreviewNote = preview == null
            ? _tensionJob.PreviewCount(true) > 0
                ? Text("已有张力线。勾选覆盖可预览，点应用才会替换。", "Enable replacement to preview. Only Apply changes the curve.")
                : Text("请检查音符是否重叠或超出片段。", "Check for overlaps or notes outside the part.")
            : Text($"音符 {preview.First + 1}–{preview.Last + 1}", $"Notes {preview.First + 1}–{preview.Last + 1}")
                + (preview.Plot.Excerpt ? " …" : "");
    }

    /// <summary>反复拖动滑杆时复用面板原始快照。</summary>
    private void RefreshPreview()
    {
        if (_settingPreset || Busy || !Selected.HasPreview || !Selected.Available) return;
        Error = string.Empty;
        if (Selected.Mode == TuningMode.Tension)
        {
            try { RefreshTension(); }
            catch (ArgumentException e)
            {
                Preview = null;
                CanCycle = false;
                PreviewPeak = PlaybackHint = "";
                PreviewNote = Text(e.Message, "Check the selection and TENC settings.");
            }
            return;
        }
        bool live = Selected.IsLivePitch;
        if (live && !EditingLivePitch) return;
        SmartPitchSettings? settings = live ? ReadVoice() with { ReplaceExisting = true } : ReadPitch();
        UpdatePitchPreset(settings);
        if (settings == null)
        {
            Preview = null;
            CanCycle = false;
            PreviewNote = Text("请输入有效的随机种子。", "Enter a valid seed.");
            PreviewPeak = string.Empty;
            return;
        }
        SmartPitch.Job? job = live ? _livePreviewJob : _previewJob ??= SmartPitch.Prepare(_project, _part, _notes, settings);
        PlaybackHint = job?.PlaybackHint switch
        {
            PitchPlaybackHint.Disconnected => Text("音高输出未接入 PITD，请检查表情图。", "Connect PITD to the pitch output to hear changes."),
            PitchPlaybackHint.Override => Text("此范围含 PITO，播放时可能优先使用覆盖音高。", "PITO may override PITD in this range."),
            _ => string.Empty
        };
        int count = job?.PreviewCount(settings.ReplaceExisting) ?? 0;
        CanCycle = count > 1;
        if (_previewIndex >= count) _previewIndex = 0;
        Preview = job?.Preview(settings, _previewIndex);
        if (Preview is not { } preview)
        {
            PreviewNote = live ? Text("没有可预览的音符，已选版本优先。", "No notes to preview. Active takes have priority.") : job?.PreviewCount(true) > 0
                ? Text("勾选包含手绘音高的音符即可预览。手绘 PITD 会保留。", "Include hand-drawn notes to preview. PITD is preserved.")
                : Text("请检查音符是否重叠或超出片段。", "Check for overlaps or notes outside the part.");
            PreviewPeak = string.Empty;
            return;
        }
        int index = preview.NoteIndex + 1;
        PreviewNote = live ? Text($"第 {index} 个音符 · Live", $"Note {index} · Live")
            : preview.Excerpt ? Text($"第 {index} 个音符 · 起音", $"Note {index} · Attack")
            : Text($"第 {index} 个音符 · PITD", $"Note {index} · PITD");
        PreviewPeak = Text($"峰值 {preview.PeakCents} 音分", $"Peak {preview.PeakCents} cents");
    }

    private bool StillCurrent() => DocManager.Inst.Project == _project && _editor.EditingVoicePart == _part &&
        _project.parts.Contains(_part) && (uint)_part.trackNo < (uint)_project.tracks.Count && _project.tracks[_part.trackNo] == _track &&
        ReferenceEquals(_track.Singer, _singer) && _renderer == _track.RendererSettings?.Renderer &&
        !DocManager.Inst.HasOpenUndoGroup && !PianoRollViewModel.IsBatchEditRunning && _notes.All(_part.notes.Contains) &&
        (WholePart ? _editor.SelectedNotes.Count == 0 && _notes.Length == _part.notes.Count :
            new HashSet<UNote>(_notes).SetEquals(_editor.SelectedNotes));

    /// <summary>版本切换由单独的按钮提交。查看列表和预览均不改动工程。</summary>
    private void ChangeVersion(bool selectionOnly, bool delete)
    {
        if (Busy || (uint)VersionIndex >= (uint)_versions.Count || !Selected.IsPitch) return;
        if (!StillCurrent() || !_versions.SequenceEqual(PitchTakes.List(_part)))
        {
            Error = Text("选区或版本已变化，请重新打开调音面板。", "Selection or takes changed. Reopen Smart tuning.");
            return;
        }
        int id = _versions[VersionIndex].Id;
        var result = delete ? PitchTakes.Delete(_part, id)
            : selectionOnly ? PitchTakes.ApplyToSelection(_part, id, _notes) : PitchTakes.Select(_part, id);
        if (!result.Ok || _versions.SequenceEqual(PitchTakes.List(_part)))
            Error = Text(result.Summary, "No changes to the selected pitch.");
        else RaiseClose(Text(result.Summary, delete ? "Take deleted." : "Pitch take applied."));
    }

    internal void CancelGeneration() => _active?.Cancel();

    /// <summary>退出、系统返回和取消都必须阻止异步任务继续提交。</summary>
    public override void RequestBack()
    {
        CancelGeneration();
        base.RequestBack();
    }

    private async Task ApplyAsync()
    {
        if (Busy || Selected.IsLivePitch || !Confirmed || !Selected.Available) return;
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
                case TuningMode.Singing:
                    if (Singing?.HasChanges != true) return;
                    var singingResult = Singing.Apply();
                    if (singingResult.Ok) RaiseClose(singingResult.Summary);
                    else Error = Text(singingResult.Summary, "The score changed. Reopen Singing controls.");
                    return;
                case TuningMode.Retake:
                    if ((uint)RetakeIndex >= (uint)RetakeLabels.Length)
                    {
                        Error = Text("请选择重录维度。", "Choose a retake dimension.");
                        return;
                    }
                    var take = await PerformanceRetake.RequestAsync(_project, _part, _notes,
                        (RetakeDimension)RetakeIndex, p[0], Toggle, cancel.Token, StillCurrent);
                    if (cancel.IsCancellationRequested) return;
                    if (!take.Ok || take.Detail == null)
                    {
                        Error = Text(take.Summary, "Retake failed. Check the model and selected notes.");
                        return;
                    }
                    using (var data = System.Text.Json.JsonDocument.Parse(take.Detail))
                    {
                        if (!data.RootElement.GetProperty("written").GetBoolean())
                        {
                            Error = Text(take.Summary, "No changes. Check voice support, phonemes and replacement settings.");
                            return;
                        }
                    }
                    RaiseClose(Text(take.Summary, "Retake applied. Undo once to restore the previous take."));
                    return;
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
                        Error = Text("没有新变化。请更换种子，或检查重叠音符、表现力和手绘音高选项。",
                            "No new changes. Try another seed or check overlap, expression and hand-drawn pitch options.");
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
                case TuningMode.Tension:
                    var tensionJob = _tensionJob ?? new SmartTension(_project, _part, _notes);
                    var tensionSettings = ReadTension();
                    Progress<int> tensionProgress = new(value => { if (_active == cancel) ProgressValue = value; });
                    var tension = await Task.Run(() => tensionJob.Generate(tensionSettings, cancel.Token, tensionProgress), cancel.Token);
                    cancel.Token.ThrowIfCancellationRequested();
                    if (revision != DocManager.Inst.Revision || !StillCurrent())
                    {
                        Error = stale;
                        return;
                    }
                    var applied = tension.Apply();
                    if (!applied.Ok || tension.GeneratedNotes == 0)
                    {
                        Error = Text(applied.Summary, "No changes. Check your selection, strength and replacement settings.");
                        return;
                    }
                    var tenc = _editor.AvailableExpressions.FirstOrDefault(x => x.Key == Expr.TENC);
                    if (tenc != null) _editor.SelectPrimaryExpressionCommand.Execute(tenc);
                    RaiseClose(Text(applied.Summary, $"Tension generated for {tension.GeneratedNotes} notes."));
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
