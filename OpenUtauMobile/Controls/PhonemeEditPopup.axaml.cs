using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Themes.OpenUtauMobile.Tokens.Semantic;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.Controls;

/// <summary>使用所属轨道的真实别名辅助编辑，提交仍由原有命令负责。</summary>
public partial class PhonemeEditPopup : PopupDialogControl
{
    private PhonemeEditViewModel? _viewModel;
    private USinger? _singer;
    private string[]? _allAliases;
    private int _queryVersion;
    private bool _choosingAlias;

    public PhonemeEditPopup()
    {
        InitializeComponent();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnbindEditor();
        if (DataContext is not PhonemeEditViewModel vm) return;
        _viewModel = vm;
        vm.FocusRequested += FocusInput;
        vm.PropertyChanged += OnDraftChanged;
        FocusInput();
    }

    private void UnbindEditor()
    {
        _queryVersion++;
        if (_viewModel != null)
        {
            _viewModel.FocusRequested -= FocusInput;
            _viewModel.PropertyChanged -= OnDraftChanged;
        }
        _viewModel = null;
        _singer = null;
        _allAliases = null;
        AliasItems.ItemsSource = null;
        AliasStatus.Text = null;
    }

    /// <summary>从错误详情返回编辑时恢复输入焦点，沿用原有别名草稿。</summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DataContextChanged += OnDataContextChanged;
        OnDataContextChanged(this, EventArgs.Empty);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DataContextChanged -= OnDataContextChanged;
        UnbindEditor();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>同一编辑会话只在一个声部内切换，按音素引用定位一次，不依赖当前选中轨道。</summary>
    private static USinger? FindSinger(UPhoneme? phoneme)
    {
        if (phoneme == null) return null;
        UProject project = DocManager.Inst.Project;
        int track = project.parts.OfType<UVoicePart>().FirstOrDefault(part => part.phonemes.Contains(phoneme))?.trackNo ?? -1;
        return track >= 0 && track < project.tracks.Count ? project.tracks[track].Singer : null;
    }

    /// <summary>打开和切换音素时展示全部，不能把刚载入的别名当作用户筛选词。</summary>
    private void FocusInput()
    {
        _singer ??= FindSinger(_viewModel?.CurrentPhoneme);
        _ = SearchAsync(string.Empty);
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel == null || DialogKeyboard.IsComposing(PhonemeAliasInput)) return;
            PhonemeAliasInput.Focus();
            PhonemeAliasInput.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void OnDraftChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_choosingAlias && e.PropertyName == nameof(PhonemeEditViewModel.CurrentAlias))
        {
            _ = SearchAsync(_viewModel?.CurrentAlias?.Trim() ?? string.Empty);
        }
    }

    private void OnShowAll(object? sender, RoutedEventArgs e) => _ = SearchAsync(string.Empty);

    private void OnAliasClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel == null || sender is not Button { DataContext: string alias } ||
            DialogKeyboard.IsComposing(PhonemeAliasInput)) return;

        // 点击只写草稿，保留当前筛选和滚动位置以便继续挑选。
        _choosingAlias = true;
        try
        {
            _viewModel.CurrentAlias = alias;
        }
        finally
        {
            _choosingAlias = false;
        }
    }

    /// <summary>合并连续输入；切换、关闭或重新打开弹窗后不接收旧查询结果。</summary>
    private async Task SearchAsync(string query)
    {
        int version = ++_queryVersion;
        if (_singer is not { Found: true, Loaded: true } singer)
        {
            AliasItems.ItemsSource = null;
            AliasStatus.Text = L.S("LyricEdit.NoSinger");
            return;
        }

        AliasItems.IsEnabled = false;
        AliasStatus.Text = null;
        if (query.Length > 0)
        {
            await Task.Delay(120);
            if (version != _queryVersion) return;
        }

        string[] aliases;
        try
        {
            aliases = query.Length == 0 && _allAliases != null
                ? _allAliases
                : await Task.Run(() => FindAliases(singer, query));
        }
        catch (Exception error)
        {
            Log.Warning(error, "查询音素别名失败");
            aliases = [];
        }

        if (version != _queryVersion) return;
        if (query.Length == 0) _allAliases = aliases;
        AliasScroll.Offset = default;
        AliasItems.ItemsSource = aliases;
        AliasItems.IsEnabled = true;
        AliasStatus.Text = aliases.Length == 0 ? L.S("LyricEdit.NoSuggestions") : null;

        if (query.Length == 0 || aliases.Length == 0) return;
        // 等新列表完成布局；短视口放不下首行时滚过说明，仍可向上回看。
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _queryVersion) return;
            double top = AliasItems.Bounds.Y;
            if (AliasScroll.Viewport.Height < top + InteractionTokens.TouchTarget)
                AliasScroll.Offset = new Vector(0, top);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>采样库复用罗马字索引，优先展示完整匹配的假名；模型库只提供实际存在的音素。</summary>
    private static string[] FindAliases(USinger singer, string query)
    {
        if (singer is ClassicSinger || singer.Otos.Count == 0)
        {
            Dictionary<string, UOto> matches = singer.GetSuggestions(query, isAlias: true);
            if (query.Length == 0) return [.. matches.Keys];
            string term = query.ToLowerInvariant().Replace(" ", "");
            return [.. matches.OrderByDescending(pair => pair.Value.SearchTerms?.Contains(term) == true)
                .ThenBy(pair => pair.Key.Length).Select(pair => pair.Key)];
        }

        // 部分声库只在 Otos 中公开模型词表，歌词建议可能为空或并非可用别名。
        return [.. singer.Otos.Select(oto => oto.Alias)
            .Where(alias => !string.IsNullOrWhiteSpace(alias) && alias.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal).OrderBy(alias => alias.Length)];
    }
}
