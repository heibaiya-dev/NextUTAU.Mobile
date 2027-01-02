using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels.Assistant;
using OpenUtau.Core.Assistant;
using OpenUtau.Core.Assistant.Agents;
using OpenUtauMobile.Controls;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtau.App.Views {
    /// <summary>
    /// 可停靠的 AI 侧边栏，包含对话、任务抽屉和扒谱工具。
    /// 主窗口只负责摆位置、喂上下文（<see cref="UpdateContext"/>）、
    /// 打开时聚焦输入框（<see cref="FocusInput"/>）。
    /// </summary>
    public partial class AssistantSidebar : UserControl {
        AssistantSidebarViewModel? model;
        OpenUtau.App.Controls.WineFoxDock? wineFox;
        internal bool HasContent => model != null;
        bool attached, disposed, openingSettings;

        public AssistantSidebar() {
            // 手机切换全屏、平板停靠和临时离开编辑器时，只暂停界面订阅，保留同一个会话。
            AttachedToVisualTree += (_, _) => {
                if (disposed) return;
                attached = true;
                EnsureContent();
                QueueChatFollow();
            };
            DetachedFromVisualTree += (_, _) => {
                attached = false;
                tabMotionCancellation?.Cancel();
                if (!HasContent) return;
                CloseTransientMenus();
                model?.Agents.Detach();
            };
        }

        /// <summary>编辑器持有模型，隐藏再打开时不清空会话、问题草稿或扒谱结果。</summary>
        public AssistantSidebar(AssistantSidebarViewModel vm) : this() => InitializeContent(vm);

        AssistantSidebarViewModel EnsureContent() {
            if (model == null) InitializeContent(new AssistantSidebarViewModel());
            if (!disposed && attached) model!.Agents.Attach(model.Chat.SessionId);
            return model!;
        }

        void InitializeContent(AssistantSidebarViewModel viewModel) {
            model = viewModel;
            DataContext = viewModel;
            InitializeComponent();
            wineFox = new OpenUtau.App.Controls.WineFoxDock(viewModel, WineFoxDesk, WineFoxSeat, WineFoxCrewSeat,
                WineFoxBubble, WineFoxMessage, WineFoxRecall, OpenWineFoxChat);
            wineFox.Session.RequestChanged += UpdateQuestionCard;
            AgentTrackEditsToggle.IsCheckedChanged += (_, _) => TrackingChanged?.Invoke(this, EventArgs.Empty);
            // TextBox with AcceptsReturn swallows Enter in its class handler; listen on the
            // tunnel route so plain Enter sends before the newline is inserted.
            ChatInputBox.AddHandler(KeyDownEvent, OnChatInputKeyDown, RoutingStrategies.Tunnel);
            viewModel.Transcribe.ConfirmModelDownload = async name =>
                !disposed && await OptionConfirmPopupService.ShowAsync("下载本地模型？", name,
                    [new OptionConfirmOption("取消", "no", isDefault: true),
                     new OptionConfirmOption("下载", "yes", isPrimary: true)]) == "yes";
            FluentMotion.RevealOnToggle(this, AgentWelcome, 0, 9, milliseconds: 260);
            FluentMotion.RevealOnToggle(AgentWelcome, WineFoxDesk, 0, 14, bothWays: true, milliseconds: 220);
            FluentMotion.RevealOnToggle(AgentWelcome, AgentShortcuts, 0, 8);
            FluentMotion.RevealOnToggle(HistoryPanel, HistoryPanel, 0, -8);
            FluentMotion.RevealOnToggle(CommandsPanel, CommandsPanel, 0, 10);
            FluentMotion.RevealOnToggle(TaskLayer, TaskDrawerSurface, 20, 0, milliseconds: 210);
            ViewModel.Chat.ContentChanged += OnChatContentChanged;
            ChatScroller.ScrollChanged += OnChatScrollChanged;
            ViewModel.Chat.DraftPrepared += OnDraftPrepared;
            SizeChanged += OnSidebarSizeChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ViewModel.Chat.ConfirmAction = wineFox.Session.ConfirmAsync;
            ViewModel.Chat.ModelSetupRequested += PromptSetup;
            ViewModel.Chat.PropertyChanged += OnChatPropertyChanged;
            if (ViewModel.Chat.PendingQuestion != null) UpdateQuestionCard();
        }

        void OnDraftPrepared() {
            if (!attached || !IsEffectivelyVisible) return;
            ChatInputBox.Focus();
            ChatInputBox.CaretIndex = ChatInputBox.Text?.Length ?? 0;
        }

        void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs change) {
            if (disposed) return;
            if (change.PropertyName == nameof(ViewModel.Chat.SessionId)) {
                SessionChanged?.Invoke(this, EventArgs.Empty);
                followChat = true;
                QueueChatFollow();
                ViewModel.IsTaskCenterOpen = false;
                if (attached) ViewModel.Agents.Attach(ViewModel.Chat.SessionId);
            }
            if (change.PropertyName == nameof(ViewModel.Chat.IsRunning) && ViewModel.Chat.IsRunning) CloseTransientMenus();
            if (change.PropertyName == nameof(ViewModel.Chat.IsTranscriptVisible)) QueueChatFollow();
        }

        /// <summary>按余下高度给计划、队列、问答及输入框分配独立可滚动区域，适配横屏和输入法。</summary>
        void OnSidebarSizeChanged(object? sender, SizeChangedEventArgs e) {
            wineFox?.Resize(e.NewSize.Width, e.NewSize.Height);
            double height = e.NewSize.Height;
            if (height <= 0 || e.NewSize.Width <= 0) return;
            bool compact = height < 420;
            AgentSurface.Classes.Set("compact", compact);
            AgentSurface.Classes.Set("short", height < 290);
            AgentProviderOffer.MaxHeight = compact ? 0 : double.PositiveInfinity;
            AgentSurface.Classes.Set("narrow", e.NewSize.Width < 390);
            TaskDrawerSurface.Width = Math.Clamp(e.NewSize.Width - 14, 0, 390);
            AgentPlanScroller.MaxHeight = Math.Clamp((height - 300) * .35, 70, 138);
            AgentQueueScroller.MaxHeight = Math.Clamp((height - 260) * .26, 54, 108);
            ActivityViewport.MaxHeight = Math.Clamp((height - 190) * .40, 52, 240);
            // 最坏情况仍给题卡和按钮留出可滚动区域，不让计划展开把输入区推到屏幕外。
            ComposerViewport.MaxHeight = Math.Max(76, height - 84 - ActivityViewport.MaxHeight);
            ChatInputBox.MaxHeight = Math.Clamp((height - 210) * .25, 42, 120);
            TranscribeStatus.MaxHeight = Math.Clamp((height - 220) * .35, 32, 96);
            if (QuestionHost.Content is AssistantQuestionCard card) card.SizeForSidebar(height);
            if (QuestionHost.Content is OpenUtau.App.Controls.WineFoxApprovalCard approval) approval.SizeForSidebar(height);
            Grid.SetRowSpan(HistoryPanel, compact ? 4 : 1);
            Grid.SetRowSpan(CommandsPanel, compact ? 4 : 1);
            if (ModelPopup.Child is ReasoningEffortPopover picker) picker.SizeForViewport(e.NewSize);
        }

        /// <summary>只在编辑器永久释放时调用；收起、换向或切换工作区不应结束会话。</summary>
        public void DisposeSession() {
            if (disposed) return;
            disposed = true;
            wineFox?.Dispose();
            wineFox = null;
            if (model == null) return;
            model.Chat.ModelSetupRequested -= PromptSetup;
            CloseTransientMenus();
            tabMotionCancellation?.Cancel();
            model.PropertyChanged -= OnViewModelPropertyChanged;
            model.Chat.ContentChanged -= OnChatContentChanged;
            model.Chat.DraftPrepared -= OnDraftPrepared;
            model.Chat.PropertyChanged -= OnChatPropertyChanged;
            model.Chat.ConfirmAction = null;
            model.Chat.RefreshContext = null;
            model.Agents.Detach();
            model.Chat.Dispose();
            model.Transcribe.Dispose();
        }

        /// <summary>使用编辑器已有的选轨、后台进度和撤销流程，仅传入音频路径及工程时间偏移。</summary>
        internal Func<string, double, Task>? ExtractPitchToTrackAsync { get; init; }

        public event EventHandler? TrackingChanged;
        public event EventHandler? SessionChanged;

        /// <summary>追踪状态交由编辑器决定如何展示钢琴卷帘，不打开原生桌面窗口。</summary>
        public bool IsTracking {
            get => HasContent && AgentTrackEditsToggle.IsChecked == true;
            set { if (HasContent && !disposed) AgentTrackEditsToggle.IsChecked = value; }
        }

        void CloseTransientMenus() {
            ModelPopup.IsOpen = false;
            if (ModeButton.Flyout is MenuFlyout { IsOpen: true } menu) menu.Hide();
            QuantizePicker.IsDropDownOpen = TargetPicker.IsDropDownOpen = false;
        }

        /// <summary>先退出最上层子菜单，未消费时交由编辑器收起工作区。绝不把返回视作授权。</summary>
        public bool TryHandleBack() {
            if (model == null || disposed) return false;
            if (wineFox?.Session.Approval is { } approval)
            {
                wineFox.Session.Decide(approval, false);
                return true;
            }
            if (ModelPopup.IsOpen) {
                if (ModelPopup.Child is ReasoningEffortPopover picker && picker.TryHandleBack()) return true;
                ModelPopup.IsOpen = false;
            } else if (ModeButton.Flyout is MenuFlyout { IsOpen: true } menu) menu.Hide();
            else if (QuantizePicker.IsDropDownOpen || TargetPicker.IsDropDownOpen) CloseTransientMenus();
            else if (model.IsTaskCenterOpen) SetTaskCenterOpen(false);
            else if (model.IsTranscribeTab) model.SelectedTab = AssistantSidebarTab.Operate;
            else if (model.Chat.ShowHistory) model.Chat.ShowHistory = false;
            else if (model.Chat.ShowTools) model.Chat.ShowTools = false;
            else if (model.Chat.ShowQueue) model.Chat.ShowQueue = false;
            else if (model.Chat.HasPlan && model.Chat.ShowPlan) model.Chat.ShowPlan = false;
            else return false;
            return true;
        }

        async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) {
            if (e.PropertyName == nameof(AssistantSidebarViewModel.SelectedTab)) {
                await AnimateTabChangeAsync();
            }
        }

        async System.Threading.Tasks.Task AnimateTabChangeAsync() {
            var next = ViewModel.SelectedTab;
            if (displayedTab == next) {
                return;
            }
            int direction = next > displayedTab ? 1 : -1;
            displayedTab = next;
            tabMotionCancellation?.Cancel();
            var cancellation = new CancellationTokenSource();
            tabMotionCancellation = cancellation;
            try {
                // 不直接写 IsVisible：页面可见性始终由 VM 绑定控制，连续切页不会覆盖绑定。
                Control[] pages = [OperatePage, TranscribeSurface];
                foreach (Control page in pages) {
                    page.Opacity = 1;
                    FluentMotion.SetTransform(page, 0);
                }
                if (IsVisible && !FluentMotion.ReducedMotion) {
                    var incoming = PageControl(next);
                    FluentMotion.SetTransform(incoming, 6 * direction);
                    incoming.Opacity = 0;
                    await FluentMotion.SlideAsync(incoming, 6 * direction, 0, 0, 1, 135,
                        FluentMotion.Enter, cancellation.Token);
                }
            } catch (OperationCanceledException) {
                // 新切换取代旧动画；控件的绑定仍是可见性唯一来源。
            } finally {
                if (ReferenceEquals(tabMotionCancellation, cancellation)) {
                    tabMotionCancellation = null;
                    PageControl(ViewModel.SelectedTab).Opacity = 1;
                    FluentMotion.SetTransform(PageControl(ViewModel.SelectedTab), 0);
                }
                cancellation.Dispose();
            }
        }

        Control PageControl(AssistantSidebarTab tab) => tab switch {
            AssistantSidebarTab.Transcribe => TranscribeSurface,
            _ => OperatePage,
        };

        /// <summary>用户点了标题栏的关闭按钮；主窗口接到后把侧栏隐藏即可。</summary>
        public event EventHandler? CloseRequested;

        public AssistantSidebarViewModel ViewModel => model ?? EnsureContent();
        CancellationTokenSource? tabMotionCancellation;
        AssistantSidebarTab displayedTab = AssistantSidebarTab.Operate;

        /// <summary>刷新当前上下文（工程 / 片段 / 选中音符），并同步给工具层。</summary>
        public void UpdateContext(AssistantContext context) {
            ViewModel.UpdateContext(context);
        }

        /// <summary>聚焦底部输入框。</summary>
        public void FocusInput() {
            if (disposed || !attached || !IsEffectivelyVisible || ViewModel.IsTranscribeTab) return;
            if (QuestionHost.Content is AssistantQuestionCard card) card.FocusAnswer();
            else if (QuestionHost.Content is OpenUtau.App.Controls.WineFoxApprovalCard approval) approval.FocusDeny();
            else ChatInputBox.Focus();
        }

        /// <summary>从桌宠返回完整会话，沿用既有的侧栏打开流程和问题卡。</summary>
        void OpenWineFoxChat()
        {
            if (model == null) return;
            model.SelectedTab = AssistantSidebarTab.Operate;
            model.IsTaskCenterOpen = model.Chat.ShowHistory = model.Chat.ShowTools = false;
            followChat = true;
            QueueChatFollow();
            QuestionRequested?.Invoke(this, EventArgs.Empty);
            if (TopLevel.GetTopLevel(this) is Window window)
            {
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
            }
            Dispatcher.UIThread.Post(FocusInput, DispatcherPriority.Input);
        }

        public event EventHandler? QuestionRequested;
        /// <summary>停靠时在酒狐身下显示请求，拖出后小窗也可处理同一份请求。</summary>
        void UpdateQuestionCard() {
            if (wineFox == null) return;
            var session = wineFox.Session;
            bool hadFocus = QuestionHost.Content is Control old && old.IsKeyboardFocusWithin;
            if (!session.NeedsAttention) {
                QuestionHost.IsVisible = false;
                QuestionHost.Content = null;
                if (hadFocus && !wineFox.Floating) FocusInput();
                return;
            }
            if (session.Approval is { } approval) {
                if (QuestionHost.Content is OpenUtau.App.Controls.WineFoxApprovalCard previous &&
                    previous.Request == approval) return;
                var card = new OpenUtau.App.Controls.WineFoxApprovalCard(session, approval);
                card.SizeForSidebar(Bounds.Height);
                QuestionHost.Content = card;
            } else if (session.Questions is { } questions) {
                var card = new AssistantQuestionCard(questions);
                card.SizeForSidebar(Bounds.Height);
                QuestionHost.Content = card;
            }
            QuestionHost.IsVisible = true;
            ComposerViewport.Offset = default;
            if (!wineFox.Floating) OpenWineFoxChat();
        }

        bool followChat = true;
        bool chatFollowQueued;
        internal bool TrackAssistantEdits {
            get => IsTracking;
            set => IsTracking = value;
        }

        void OnChatContentChanged(object? sender, EventArgs e) => QueueChatFollow();

        void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e) {
            if (!ReferenceEquals(e.Source, ChatScroller) || !ChatScroller.IsEffectivelyVisible) return;
            // Markdown arrives after the message event, so follow the measured extent as well.
            if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) {
                QueueChatFollow();
            } else if (e.OffsetDelta.Y != 0) {
                followChat = ChatScroller.Extent.Height - ChatScroller.Viewport.Height - ChatScroller.Offset.Y <= 24;
            }
        }

        void QueueChatFollow() {
            if (disposed || !attached || !followChat || chatFollowQueued || !ChatScroller.IsEffectivelyVisible) return;
            chatFollowQueued = true;
            Dispatcher.UIThread.Post(() => {
                chatFollowQueued = false;
                if (!disposed && attached && followChat && ChatScroller.IsEffectivelyVisible) ChatScroller.ScrollToEnd();
            }, DispatcherPriority.Background);
        }

        void OnCloseClick(object? sender, RoutedEventArgs e) {
            CloseTransientMenus();
            ViewModel.IsTaskCenterOpen = false;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        // 点击建议先填入草稿，用户确认后发送；扒谱建议切到独立的扒谱页。
        void OnQuickPromptClick(object? sender, RoutedEventArgs e) {
            if (sender is not Button button) {
                return;
            }
            if (button.Tag is string tag && tag == "transcribe") {
                ViewModel.Chat.ShowTools = ViewModel.Chat.ShowHistory = false;
                ViewModel.SelectedTab = AssistantSidebarTab.Transcribe;
                return;
            }
            if (button.Tag is string tagValue) {
                if (tagValue is "tools" or "pitch-tools") {
                    ViewModel.Chat.ToolSearch = tagValue == "pitch-tools" ? "音高线" : "";
                    ViewModel.Chat.ShowTools = true;
                    AgentCommandScroller.Offset = default;
                    Dispatcher.UIThread.Post(() => AgentToolSearch.Focus(), DispatcherPriority.Input);
                } else ViewModel.Chat.PrepareDraft(tagValue);
            }
        }

        // 回车发送；Shift+回车、Ctrl+回车换行。
        void OnChatInputKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key == Key.Escape && (ViewModel.Chat.ShowTools || ViewModel.Chat.ShowHistory)) {
                ViewModel.Chat.ShowTools = ViewModel.Chat.ShowHistory = false;
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter || DialogShell.IsTextInputComposing(ChatInputBox)
                    || e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                    || e.KeyModifiers.HasFlag(KeyModifiers.Control)) {
                return;
            }
            e.Handled = true;
            ViewModel.Chat.Send();
        }

        void OnModelSettingsClick(object? sender, RoutedEventArgs e) {
            OpenModelSettings();
        }

        async void OpenModelSettings() {
            if (openingSettings || disposed) return;
            openingSettings = true;
            CloseTransientMenus();
            try {
                await OpenUtauMobile.AgentModels.ModelPanel.ShowAsync();
                if (!disposed) RefreshAfterSettings();
            } catch (Exception error) {
                Log.Warning(error, "无法打开或刷新 Agent 模型设置");
                ToastService.Enqueue("无法读取模型设置，请稍后重试。");
            } finally {
                openingSettings = false;
            }
        }

        async void OnModelCenterClick(object? sender, RoutedEventArgs e) {
            if (openingSettings || disposed) return;
            openingSettings = true;
            try {
                await OpenUtauMobile.ModelCenter.ModelCenterPanel.ShowAsync();
                if (!disposed) ViewModel.Transcribe.RefreshEngineStatus();
            } catch (Exception error) {
                Log.Warning(error, "无法打开模型资源管理");
                ToastService.Enqueue("无法打开模型资源，请稍后重试。");
            } finally {
                openingSettings = false;
            }
        }

        void OnTaskCenterClick(object? sender, RoutedEventArgs e) => SetTaskCenterOpen(!ViewModel.IsTaskCenterOpen);
        void OnTaskBackdropPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e) => SetTaskCenterOpen(false);
        void OnTaskCenterKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key != Key.Escape) return;
            SetTaskCenterOpen(false);
            e.Handled = true;
        }
        void SetTaskCenterOpen(bool open) {
            ViewModel.IsTaskCenterOpen = open;
            if (open) CloseTaskCenterButton.Focus(); else AgentTaskCenterButton.Focus();
        }
        void OnBackToChat(object? sender, RoutedEventArgs e) {
            ViewModel.SelectedTab = AssistantSidebarTab.Operate;
            QueueChatFollow();
        }

        void OnHistoryClick(object? sender, RoutedEventArgs e) {
            ViewModel.IsTaskCenterOpen = false;
            ViewModel.SelectedTab = AssistantSidebarTab.Operate;
            ViewModel.Chat.OpenHistory();
            if (!ViewModel.Chat.ShowHistory) FocusInput();
        }

        void OnEffortClick(object? sender, RoutedEventArgs e) {
            if (ModelPopup.IsOpen) { ModelPopup.IsOpen = false; return; }
            if (ViewModel.Chat.IsRunning) return;
            if (ViewModel.Chat.NeedsModelSetup) { PromptSetup(); return; }
            ViewModel.Chat.IsEffortOpen = true;
            ReasoningEffortPopover picker = new(ViewModel.Chat);
            picker.SizeForViewport(Bounds.Size);
            picker.HideRequested += (_, _) => ModelPopup.IsOpen = false;
            ModelPopup.Child = picker;
            ModelPopup.IsOpen = true;
        }
        void OnModelPopupClosed(object? sender, EventArgs e) {
            ModelPopup.Child = null;
            ViewModel.Chat.IsEffortOpen = false;
            if (attached && !disposed && IsEffectivelyVisible) AgentComposerModelButton.Focus();
        }
        void OnSelectMode(object? sender, RoutedEventArgs e) {
            if (sender is MenuItem { Tag: string value } && Enum.TryParse<AgentExecutionMode>(value, out var mode))
                ViewModel.Chat.SetMode(mode);
        }

        void OnNewSessionClick(object? sender, RoutedEventArgs e) {
            ViewModel.SelectedTab = AssistantSidebarTab.Operate;
            Dispatcher.UIThread.Post(FocusInput, DispatcherPriority.Input);
        }

        void OnToolToggleClick(object? sender, RoutedEventArgs e) {
            if (ViewModel.Chat.ShowTools) AgentToolSearch.Focus();
            else FocusInput();
        }

        void OnRemoveNoteAttachment(object? sender, RoutedEventArgs e) {
            ViewModel.Chat.ClearNoteAttachment();
            FocusInput();
        }

        void OnCloseToolsClick(object? sender, RoutedEventArgs e) {
            ViewModel.Chat.ShowTools = false;
            FocusInput();
        }

        void OnToolSearchKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key != Key.Escape) return;
            OnCloseToolsClick(sender, e);
            e.Handled = true;
        }

        /// <summary>文件权限及临时副本交给移动端扒谱 VM，用户取消选择不改变现有音频。</summary>
        async void OnAudioActionClick(object? sender, RoutedEventArgs e) {
            if (disposed || openingSettings || ViewModel.Transcribe.IsRunning) return;
            openingSettings = true;
            try {
                if (sender == ExtractPitchButton) {
                    var audio = ViewModel.Transcribe;
                    if (audio.CanRun && ExtractPitchToTrackAsync != null) {
                        await ExtractPitchToTrackAsync(audio.AudioPath, audio.OffsetSeconds);
                    }
                } else if (sender == PickAudioButton) {
                    await ViewModel.Transcribe.PickAudioAsync();
                } else if (ViewModel.Transcribe.CanSeparate) {
                    await ViewModel.Transcribe.ExportStemAsync(sender == SaveVocalsButton);
                }
            } catch (OperationCanceledException) { }
            catch (Exception error) {
                Log.Warning(error, "Agent 音频文件操作未完成");
                ToastService.Enqueue("无法读写音频，请检查文件格式、可用空间和存储权限。");
            } finally {
                openingSettings = false;
            }
        }

        /// <summary>触屏上删除历史会话前明确确认，避免点到行尾误删。</summary>
        async void OnDeleteSessionClick(object? sender, RoutedEventArgs e) {
            if (disposed || ViewModel.Chat.IsRunning || sender is not Button { DataContext: AssistantSessionViewModel session }) return;
            try {
                string? answer = await OptionConfirmPopupService.ShowAsync("删除会话？", session.Title,
                    [new OptionConfirmOption("取消", "cancel", isDefault: true),
                     new OptionConfirmOption("删除", "delete", isDestructive: true)]);
                if (!disposed && answer == "delete" && !ViewModel.Chat.IsRunning && ViewModel.Chat.Sessions.Contains(session)) {
                    session.DeleteCommand.Execute(null);
                }
            } catch (Exception error) {
                Log.Warning(error, "无法删除 Agent 会话");
                ToastService.Enqueue("删除会话失败，请重试。");
            }
        }
    }
}
