using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using PixelPoint = Avalonia.PixelPoint;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.ViewModels;
using Serilog;
using AView = Android.Views.View;
using NativeRect = Android.Graphics.Rect;
using NativeApplication = Android.App.Application;
using Layout = Android.Views.WindowManagerLayoutParams;

namespace OpenUtauMobile.Android.Services.Platform;

/// <summary>用户拖出酒狐时才申请“显示在其他应用上层”。收起主界面保留桌宠，关闭工程时释放所有窗口。</summary>
internal sealed class WineFoxOverlay : IDisposable
{
    private static TaskCompletionSource<bool>? permission;
    private static WineFoxOverlay? active;
    private readonly Context context;
    private readonly IWindowManager windows;
    private readonly WineFoxSession session;
    private readonly FoxView sprite;
    private readonly TextView bubble;
    private readonly Layout placement;
    private readonly Layout bubblePlacement;
    private readonly float density;
    private readonly int slop;
    private LinearLayout? panel;
    private Layout? panelPlacement;
    private EditText? input;
    private TextView? history, heading, submit, outfit;
    private LinearLayout? body, actions;
    private WineFoxQuestions? questions;
    private WineFoxApproval? approval;
    private int questionPage = -1;
    private readonly List<TextView> options = [];
    private TextView? advance;
    private ScrollView? scroll;
    private bool updating, disposed, dragging;
    private bool loading;
    private string? loaded;
    private bool mixerAtlas;
    private int screenWidth, screenHeight, startX, startY;
    private float downX, downY;
    private long downTime;
    private const int Match = ViewGroup.LayoutParams.MatchParent;
    private const int Wrap = ViewGroup.LayoutParams.WrapContent;
    private static WindowManagerTypes Kind => OperatingSystem.IsAndroidVersionAtLeast(26)
        ? WindowManagerTypes.ApplicationOverlay : WindowManagerTypes.Phone;

    /// <summary>授权流程不依赖设置页的返回码，拒绝或返回后仍能使用输入栏内的酒狐。</summary>
    internal static async Task<IDisposable?> OpenAsync(WineFoxSession session, PixelPoint screen)
    {
        if (session.IsDisposed) return null;
        if (!Settings.CanDrawOverlays(NativeApplication.Context))
        {
            string? choice = await OptionConfirmPopupService.ShowAsync("允许酒狐悬浮显示？",
                "开启后，切到桌面也能查看任务进度。点酒狐才会展开当前对话，可随时点“停靠”收回。请在系统设置中允许 NextUTAU Mobile 显示在其他应用上层。",
                [new OptionConfirmOption("暂不", "no", isDefault: true), new OptionConfirmOption("去设置", "settings", isPrimary: true)]);
            if (choice != "settings" || session.IsDisposed || !await RequestPermissionAsync()) return null;
        }
        if (OpenUtauMobile.Services.Hotfixes.HotfixService.IsAccessDenied || session.IsDisposed ||
            MainActivity.CurrentActivity is not { IsFinishing: false, IsDestroyed: false } activity ||
            activity.WindowManager == null || !Settings.CanDrawOverlays(activity)) return null;

        active?.session.ReturnToDock();
        WineFoxOverlay pet = new(activity.WindowManager, session, screen);
        try
        {
            pet.windows.AddView(pet.sprite, pet.placement);
            active = pet;
            session.Changed += pet.Update;
            pet.Update();
            return pet;
        }
        catch
        {
            pet.Dispose();
            throw;
        }
    }

    private static Task<bool> RequestPermissionAsync()
    {
        if (permission != null) return permission.Task;
        Activity? activity = MainActivity.CurrentActivity;
        if (activity == null || activity.IsFinishing || activity.IsDestroyed) return Task.FromResult(false);
        TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        permission = result;
        try
        {
            try
            {
                using Intent settings = new(Settings.ActionManageOverlayPermission,
                    global::Android.Net.Uri.Parse("package:" + activity.PackageName));
                activity.StartActivity(settings);
            }
            catch (Exception error) when (error is ActivityNotFoundException or Java.Lang.SecurityException)
            {
                using Intent list = new(Settings.ActionManageOverlayPermission);
                activity.StartActivity(list);
            }
        }
        catch (Exception error)
        {
            Log.Warning(error, "无法打开系统悬浮窗设置");
            permission = null;
            result.TrySetResult(false);
        }
        return result.Task;
    }

    /// <summary>从设置返回以及再次打开应用时重新检查，撤销授权后立即回到输入栏。</summary>
    internal static void Resumed()
    {
        if (permission == null && active == null) return;
        bool allowed = Settings.CanDrawOverlays(NativeApplication.Context);
        TaskCompletionSource<bool>? request = permission;
        permission = null;
        request?.TrySetResult(allowed);
        if (!allowed) active?.session.ReturnToDock();
        else active?.Reposition();
    }

    internal static void Shutdown()
    {
        permission?.TrySetResult(false);
        permission = null;
        active?.session.ReturnToDock();
    }

    private WineFoxOverlay(IWindowManager manager, WineFoxSession state, PixelPoint screen)
    {
        context = NativeApplication.Context;
        windows = manager;
        session = state;
        density = context.Resources?.DisplayMetrics?.Density ?? 1;
        slop = ViewConfiguration.Get(context)?.ScaledTouchSlop ?? Dp(8);
        sprite = new FoxView(context, session) { ContentDescription = "酒狐，点按查看对话，拖动调整位置" };
        sprite.Touch += Touch;
        sprite.Click += Toggle;
        sprite.SizeUpdated = Reposition;
        sprite.AtlasChanged = EnsureAtlas;
        placement = MakeLayout(Dp(112), Dp(154), WindowManagerFlags.NotFocusable);
        placement.X = screen.X - Dp(56);
        placement.Y = screen.Y - Dp(47);
        bubble = Text("", 12, "#FFFFFF");
        bubble.SetMaxLines(2);
        bubble.SetPadding(Dp(11), Dp(6), Dp(11), Dp(6));
        bubble.Background = Shape("#F22D3140", 14);
        bubble.Gravity = GravityFlags.Center;
        bubble.Ellipsize = TextUtils.TruncateAt.End;
        bubble.Click += Toggle;
        bubblePlacement = MakeLayout(Dp(156), Wrap, WindowManagerFlags.NotFocusable);
        MeasureScreen();
        ClampPosition();
    }

    private int Dp(double value) => (int)Math.Round(value * density);

    private static Layout MakeLayout(int width, int height, WindowManagerFlags extra) =>
        new(width, height, Kind, WindowManagerFlags.NotTouchModal | WindowManagerFlags.Secure | extra,
            global::Android.Graphics.Format.Translucent)
        {
            Gravity = GravityFlags.Top | GravityFlags.Left,
        };

    private void MeasureScreen()
    {
        var metrics = context.Resources!.DisplayMetrics!;
        screenWidth = metrics.WidthPixels;
        screenHeight = metrics.HeightPixels;
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && windows.CurrentWindowMetrics?.Bounds is { } bounds)
        {
            screenWidth = bounds.Width();
            screenHeight = bounds.Height();
        }
    }

    private void ClampPosition()
    {
        placement.X = Math.Clamp(placement.X, 0, Math.Max(0, screenWidth - placement.Width));
        placement.Y = Math.Clamp(placement.Y, 0, Math.Max(0, screenHeight - placement.Height - Dp(58)));
    }

    /// <summary>只移动小型独立窗口。桌面其余区域继续把触控交给下层应用。</summary>
    private void Reposition()
    {
        if (disposed) return;
        try
        {
            MeasureScreen();
            ClampPosition();
            if (sprite.IsAttachedToWindow) windows.UpdateViewLayout(sprite, placement);
            PositionBubble();
            if (panel != null && panelPlacement != null)
            {
                LayoutPanel(panelPlacement);
                if (panel.IsAttachedToWindow) windows.UpdateViewLayout(panel, panelPlacement);
            }
        }
        catch (Exception error) { LostWindow(error); }
    }

    private void PositionBubble()
    {
        bubblePlacement.X = Math.Clamp(placement.X + (placement.Width - bubblePlacement.Width) / 2,
            0, Math.Max(0, screenWidth - bubblePlacement.Width));
        bubblePlacement.Y = placement.Y > Dp(58) ? placement.Y - Dp(49) : placement.Y + placement.Height;
        if (bubble.IsAttachedToWindow) windows.UpdateViewLayout(bubble, bubblePlacement);
    }

    private void Touch(object? sender, AView.TouchEventArgs e)
    {
        if (disposed || e.Event is not { } motion) return;
        e.Handled = true;
        switch (motion.ActionMasked)
        {
            case MotionEventActions.Down:
                downX = motion.RawX;
                downY = motion.RawY;
                downTime = motion.EventTime;
                startX = placement.X;
                startY = placement.Y;
                dragging = false;
                break;
            case MotionEventActions.Move:
                int dx = (int)(motion.RawX - downX);
                int dy = (int)(motion.RawY - downY);
                if (!dragging && Math.Abs(dx) + Math.Abs(dy) < slop) break;
                if (!dragging)
                {
                    dragging = true;
                    ClosePanel();
                    session.Drag(true);
                }
                placement.X = startX + dx;
                placement.Y = startY + dy;
                try
                {
                    ClampPosition();
                    windows.UpdateViewLayout(sprite, placement);
                    PositionBubble();
                }
                catch (Exception error) { LostWindow(error); }
                break;
            case MotionEventActions.Up:
                if (!dragging)
                {
                    if (motion.EventTime - downTime > 540) session.NextCostume();
                    else sprite.PerformClick();
                }
                dragging = false;
                session.Drag(false);
                break;
            case MotionEventActions.Cancel:
                dragging = false;
                session.Drag(false);
                break;
        }
    }

    private void Toggle(object? sender, EventArgs args)
    {
        if (disposed) return;
        session.Wave();
        if (panel == null) ShowPanel();
        else ClosePanel();
    }

    private GradientDrawable Shape(string color, int radius)
    {
        GradientDrawable result = new();
        result.SetColor(Color.ParseColor(color).ToArgb());
        result.SetCornerRadius(Dp(radius));
        return result;
    }

    private TextView Text(string value, int size, string color)
    {
        TextView view = new(context) { Text = value, TextSize = size };
        view.SetTextColor(Color.ParseColor(color));
        return view;
    }

    private TextView ActionLabel(string value, Action action, bool accent = false)
    {
        TextView label = Text(value, 13, accent ? "#182944" : "#F5F6FF");
        label.Gravity = GravityFlags.Center;
        label.SetSingleLine();
        label.Background = Shape(accent ? "#B8D4FF" : "#40465A", 12);
        label.Focusable = true;
        label.Click += (_, _) => action();
        return label;
    }

    private void LayoutPanel(Layout layout)
    {
        layout.Width = Math.Min(Dp(344), Math.Max(1, screenWidth - Dp(16)));
        layout.Height = Math.Min(Dp(370), Math.Max(1, screenHeight - Dp(80)));
        layout.X = Math.Clamp(placement.X + (placement.Width - layout.Width) / 2, Dp(6),
            Math.Max(Dp(6), screenWidth - layout.Width - Dp(6)));
        layout.Y = placement.Y > layout.Height ? placement.Y - layout.Height :
            Math.Max(0, Math.Min(placement.Y + placement.Height, screenHeight - layout.Height - Dp(66)));
    }

    /// <summary>展开后才创建可输入的会话窗。确认与问答共用原助手的请求对象。</summary>
    private void ShowPanel()
    {
        if (disposed || panel != null) return;
        try
        {
            panel = new LinearLayout(context) { Orientation = Orientation.Vertical, Background = Shape("#FB272A36", 22) };
            panel.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
            panelPlacement = MakeLayout(1, 1, WindowManagerFlags.WatchOutsideTouch);
            panelPlacement.SoftInputMode = SoftInput.AdjustResize;
            LayoutPanel(panelPlacement);
            LinearLayout header = new(context) { Orientation = Orientation.Horizontal };
            heading = Text(session.Title, 15, "#FFFFFF");
            heading.SetSingleLine();
            heading.Gravity = GravityFlags.CenterVertical;
            heading.Ellipsize = TextUtils.TruncateAt.End;
            heading.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
            header.AddView(heading, new LinearLayout.LayoutParams(0, Match, 1));
            header.AddView(ActionLabel("收起", ClosePanel), Dp(58), Match);
            panel.AddView(header, Match, Dp(38));
            scroll = new ScrollView(context);
            history = Text("", 14, "#F2F4FF");
            history.SetLineSpacing(Dp(3), 1);
            history.SetPadding(0, Dp(8), 0, Dp(8));
            history.SetTextIsSelectable(true);
            body = new LinearLayout(context) { Orientation = Orientation.Vertical };
            body.AddView(history, Match, Wrap);
            scroll.AddView(body, Match, Wrap);
            panel.AddView(scroll, new LinearLayout.LayoutParams(Match, 0, 1));
            input = new EditText(context)
            {
                TextSize = 15,
                Background = Shape("#383D50", 12),
                InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine,
                Gravity = GravityFlags.CenterVertical | GravityFlags.Start,
            };
            input.SetMaxLines(3);
            input.SetFilters([new InputFilterLengthFilter(20000)]);
            input.SetPadding(Dp(10), Dp(7), Dp(10), Dp(7));
            input.SetTextColor(Color.White);
            input.SetHintTextColor(Color.ParseColor("#BBC4DA"));
            input.TextChanged += InputChanged;
            panel.AddView(input, Match, Dp(56));
            actions = new LinearLayout(context) { Orientation = Orientation.Horizontal };
            actions.SetPadding(0, Dp(8), 0, 0);
            outfit = ActionLabel("换装", session.NextCostume);
            submit = ActionLabel(session.PrimaryAction, Send, true);
            AddChatButtons();
            panel.AddView(actions, Match, Dp(49));
            panel.Touch += OutsideTouch;
            windows.AddView(panel, panelPlacement);
            session.SetExpanded(true);
        }
        catch (Exception error)
        {
            Log.Warning(error, "无法展开酒狐对话");
            ClosePanel();
            FullChat();
        }
    }

    private void OutsideTouch(object? sender, AView.TouchEventArgs e)
    {
        if (e.Event?.ActionMasked == MotionEventActions.Outside) ClosePanel();
    }

    private void InputChanged(object? sender, TextChangedEventArgs e)
    {
        if (updating || input == null || disposed || approval != null) return;
        if (questions != null) questions.Edit(questionPage, input.Text ?? "");
        else session.Draft = input.Text ?? "";
    }

    private void AddButton(TextView button, float weight = 1)
    {
        LinearLayout.LayoutParams cell = new(0, Match, weight);
        cell.SetMargins(Dp(2), 0, Dp(2), 0);
        actions!.AddView(button, cell);
    }

    private void AddChatButtons()
    {
        AddButton(outfit!);
        AddButton(ActionLabel("停靠", session.ReturnToDock));
        AddButton(ActionLabel("会话", FullChat));
        AddButton(submit!, 1.4f);
    }

    /// <summary>只在请求更换或翻页时重建控件；输入每个字符时不重建按钮和输入法连接。</summary>
    private void BindRequest()
    {
        if (body == null || actions == null || input == null || history == null || heading == null) return;
        WineFoxApproval? nextApproval = session.Approval;
        WineFoxQuestions? form = nextApproval == null ? session.Questions : null;
        if (approval == nextApproval && questions == form && questionPage == (form?.Page ?? -1)) return;
        if (questions != null) questions.Changed -= SyncQuestion;
        questions = form;
        approval = nextApproval;
        int page = questionPage = form?.Page ?? -1;
        body.RemoveAllViews();
        actions.RemoveAllViews();
        options.Clear();
        advance = null;
        scroll?.ScrollTo(0, 0);
        updating = true;
        input.Text = "";
        input.Enabled = true;
        input.Visibility = approval == null ? ViewStates.Visible : ViewStates.Gone;
        input.SetFilters([new InputFilterLengthFilter(form != null ?
            OpenUtau.Core.Assistant.Agents.AgentQuestionPrompt.MaxAnswerLength : 20000)]);
        updating = false;
        if (nextApproval != null)
        {
            heading.Text = "酒狐 · 确认工具调用";
            TextView tool = Text(nextApproval.Label, 15, "#FFE3AC");
            tool.SetPadding(0, Dp(10), 0, Dp(6));
            body.AddView(tool, Match, Wrap);
            if (nextApproval.Tool != nextApproval.Label)
                body.AddView(Text(nextApproval.Tool, 12, "#C7CFEC"), Match, Wrap);
            TextView args = Text(nextApproval.Arguments, 13, "#F4F6FF");
            args.SetPadding(0, Dp(6), 0, Dp(8));
            args.SetTextIsSelectable(true);
            body.AddView(args, Match, Wrap);
            // 绑定该次调用本身。仅点击明确的允许按钮才提交同意。
            AddButton(ActionLabel("拒绝", () => session.Decide(nextApproval, false)));
            AddButton(ActionLabel("会话", FullChat));
            TextView allow = ActionLabel("仅允许本次", () => session.Decide(nextApproval, true), true);
            allow.FilterTouchesWhenObscured = true;
            AddButton(allow, 1.7f);
        }
        else if (form != null)
        {
            form.Changed += SyncQuestion;
            heading.Text = $"酒狐 · 提问 {page + 1}/{form.Count}";
            var item = form.Item;
            TextView title = Text(item.Header + (item.Multiple && item.Options.Count != 0 ? " · 可多选" : ""), 13, "#B8D4FF");
            title.SetPadding(0, Dp(8), 0, Dp(4));
            body.AddView(title, Match, Wrap);
            body.AddView(Text(item.Question, 15, "#FFFFFF"), Match, Wrap);
            for (int i = 0; i < item.Options.Count; i++)
            {
                int choice = i;
                TextView option = ActionLabel("", () => form.Toggle(page, choice));
                option.SetSingleLine(false);
                option.Gravity = GravityFlags.Start | GravityFlags.CenterVertical;
                option.SetPadding(Dp(10), Dp(9), Dp(10), Dp(9));
                option.SetMinHeight(Dp(42));
                options.Add(option);
                LinearLayout.LayoutParams line = new(Match, Wrap);
                line.SetMargins(0, Dp(6), 0, Dp(3));
                body.AddView(option, line);
            }
            AddButton(ActionLabel("跳过", form.Skip));
            if (page > 0) AddButton(ActionLabel("上一题", () => form.Back(page)), 1.2f);
            AddButton(ActionLabel("会话", FullChat));
            advance = ActionLabel(form.NextLabel, () => form.Advance(page), true);
            AddButton(advance, 1.5f);
            SyncQuestion();
        }
        else
        {
            body.AddView(history, Match, Wrap);
            AddChatButtons();
        }
    }

    private void SyncQuestion()
    {
        if (disposed || input == null || questions == null) return;
        if (questions.Page != questionPage) { BindRequest(); return; }
        input.Enabled = !questions.Completed;
        input.Hint = questions.Placeholder;
        if (input.Text != questions.Text)
        {
            updating = true;
            input.Text = questions.Text;
            input.SetSelection(input.Text?.Length ?? 0);
            updating = false;
        }
        for (int i = 0; i < options.Count; i++)
        {
            TextView view = options[i];
            bool selected = questions.Selected(i);
            if (view.Selected == selected && !string.IsNullOrEmpty(view.Text)) continue;
            var option = questions.Item.Options[i];
            view.Selected = selected;
            view.Text = (selected ? "✓  " : "") + option.Label +
                (string.IsNullOrEmpty(option.Description) ? "" : "\n" + option.Description);
            view.Background = Shape(selected ? "#355583" : "#383D50", 11);
        }
        if (advance == null) return;
        advance.Enabled = questions.CanAdvance;
        advance.Alpha = questions.CanAdvance ? 1f : .45f;
    }

    private void Send()
    {
        if (input == null || disposed || session.NeedsAttention) return;
        session.Draft = input.Text ?? "";
        if (session.RequiresFullChat)
        {
            FullChat();
            return;
        }
        if (session.Submit()) Update();
    }

    private void FullChat()
    {
        ClosePanel();
        if (disposed) return;
        using Intent intent = new(context, typeof(MainActivity));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ReorderToFront);
        try { context.StartActivity(intent); }
        catch (Exception error) { Log.Warning(error, "无法切回完整会话"); }
        session.OpenAssistant();
    }

    private void ClosePanel()
    {
        if (panel == null) return;
        if (input != null)
        {
            input.TextChanged -= InputChanged;
            if (input.WindowToken is { } token && context.GetSystemService(Context.InputMethodService) is InputMethodManager keyboard)
                keyboard.HideSoftInputFromWindow(token, HideSoftInputFlags.None);
        }
        panel.Touch -= OutsideTouch;
        if (questions != null) questions.Changed -= SyncQuestion;
        approval = null;
        questions = null;
        questionPage = -1;
        options.Clear();
        body = actions = null;
        advance = null;
        Remove(panel);
        panel = null;
        panelPlacement?.Dispose();
        panelPlacement = null;
        history = heading = submit = outfit = null;
        scroll = null;
        input = null;
        session.SetExpanded(false);
    }

    private void Update()
    {
        if (disposed) return;
        try
        {
            EnsureAtlas();
            sprite.Refresh();
            string message = session.Bubble;
            if (message.Length == 0 || panel != null || dragging)
            {
                Remove(bubble);
            }
            else
            {
                if (message != bubble.Text) bubble.Text = message;
                PositionBubble();
                if (!bubble.IsAttachedToWindow && bubble.Parent == null) windows.AddView(bubble, bubblePlacement);
            }
            if (input == null || panel == null || scroll == null || history == null) return;
            BindRequest();
            if (session.NeedsAttention) return;
            heading!.Text = session.Title;
            submit!.Text = session.PrimaryAction;
            outfit!.ContentDescription = session.CostumeName + "，点击换装";
            input.Hint = session.Placeholder;
            if (input.Text != session.Draft)
            {
                updating = true;
                input.Text = session.Draft;
                input.SetSelection(input.Text?.Length ?? 0);
                updating = false;
            }
            string latest = session.RecentMessages();
            if (history.Text != latest)
            {
                bool follow = !scroll.CanScrollVertically(1) || history.Text?.Length == 0;
                history.Text = latest;
                if (follow) scroll.Post(() => scroll?.FullScroll(FocusSearchDirection.Down));
            }
        }
        catch (Exception error) { LostWindow(error); }
    }

    private void EnsureAtlas()
    {
        bool mixer = session.Pose(true).Frame >= WineFoxSession.MixerOffset;
        if (!disposed && !loading && (loaded != session.SpriteKey || mixerAtlas != mixer)) _ = LoadAsync(mixer);
    }

    private async Task LoadAsync(bool mixer)
    {
        loading = true;
        string key = session.SpriteKey;
        try
        {
            using Stream source = session.OpenAtlas(true, mixer);
            Bitmap bitmap = await Task.Run(() => BitmapFactory.DecodeStream(source)
                ?? throw new InvalidDataException("无法读取酒狐图集。"));
            if (disposed || key != session.SpriteKey || mixer != (session.Pose(true).Frame >= WineFoxSession.MixerOffset))
            {
                bitmap.Dispose();
                return;
            }
            loaded = key;
            mixerAtlas = mixer;
            sprite.Replace(bitmap, mixer);
        }
        catch (Exception error) { LostWindow(error); }
        finally
        {
            loading = false;
            if (!disposed && (key != session.SpriteKey || mixer != (session.Pose(true).Frame >= WineFoxSession.MixerOffset))) Update();
        }
    }

    private void LostWindow(Exception error)
    {
        if (disposed) return;
        Log.Warning(error, "酒狐悬浮窗已失效，返回输入栏");
        Dispatcher.UIThread.Post(session.ReturnToDock);
    }

    private void Remove(AView view)
    {
        if (view.Parent == null && !view.IsAttachedToWindow) return;
        try { windows.RemoveViewImmediate(view); }
        catch (Exception error) { Log.Debug(error, "酒狐窗口已经由系统移除"); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (active == this) active = null;
        session.Changed -= Update;
        ClosePanel();
        sprite.SizeUpdated = null;
        sprite.AtlasChanged = null;
        sprite.Touch -= Touch;
        sprite.Click -= Toggle;
        bubble.Click -= Toggle;
        Remove(bubble);
        Remove(sprite);
        sprite.ReleaseAtlas();
        placement.Dispose();
        bubblePlacement.Dispose();
        session.Drag(false);
    }

    /// <summary>原生视图仅在悬浮期间逐帧裁切图集，主界面最小化后仍能显示动作。</summary>
    private sealed class FoxView : AView
    {
        private readonly WineFoxSession session;
        private readonly Paint paint = new() { FilterBitmap = true };
        private readonly NativeRect src = new(), dst = new();
        private Bitmap? atlas;
        internal Action? SizeUpdated;
        internal Action? AtlasChanged;
        private bool mixer;
        private bool ticking;
        private int frame;
        private readonly Java.Lang.Runnable advance;

        public FoxView(Context context, WineFoxSession state) : base(context)
        {
            session = state;
            advance = new Java.Lang.Runnable(Step);
            Clickable = true;
        }

        internal void Replace(Bitmap image, bool mixing)
        {
            atlas?.Dispose();
            atlas = image;
            mixer = mixing;
            Refresh();
        }

        protected override void OnConfigurationChanged(global::Android.Content.Res.Configuration? newConfig)
        {
            base.OnConfigurationChanged(newConfig);
            SizeUpdated?.Invoke();
        }

        internal void Refresh()
        {
            if (atlas == null) return;
            if (ticking) RemoveCallbacks(advance);
            Step();
        }

        private void Step()
        {
            ticking = false;
            if (atlas == null || session.IsDisposed) return;
            (int current, int delay) = session.Pose(true);
            if (mixer != (current >= WineFoxSession.MixerOffset))
            {
                AtlasChanged?.Invoke();
                return;
            }
            frame = mixer ? current - WineFoxSession.MixerOffset : current;
            Invalidate();
            if (delay > 0) ticking = PostDelayed(advance, Math.Max(8, delay));
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            if (atlas == null) return;
            var (x, y, w, h) = WineFoxSession.FrameBounds(frame, true, mixer);
            src.Set(x, y, x + w, y + h);
            dst.Set(0, 0, Width, Height);
            canvas.DrawBitmap(atlas, src, dst, paint);
        }

        internal void ReleaseAtlas()
        {
            if (ticking) RemoveCallbacks(advance);
            ticking = false;
            atlas?.Dispose();
            atlas = null;
            advance.Dispose();
            paint.Dispose();
            src.Dispose();
            dst.Dispose();
        }
    }
}
