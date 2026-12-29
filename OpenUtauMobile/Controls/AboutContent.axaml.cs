using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Hotfixes;

namespace OpenUtauMobile.Controls
{
    public partial class AboutContent : UserControl
    {
        public AboutContent()
        {
            InitializeComponent();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            HotfixPanel.IsVisible = CheckIcon.IsVisible = HotfixService.Supported;
            VersionCard.IsHitTestVisible = HotfixService.Supported;
            if (!HotfixService.Supported) return;
            HotfixService.Current.Changed += RefreshHotfixes;
            RefreshHotfixes();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            HotfixService.Current.Changed -= RefreshHotfixes;
            updateTransfer?.Cancel();
            base.OnDetachedFromVisualTree(e);
        }

        /// <summary>状态只指签名清单和已生效动作，不推断应用安装包是否为最新版。</summary>
        private void RefreshHotfixes()
        {
            HotfixService service = HotfixService.Current;
            HotfixText labels = HotfixText.Current;
            HotfixPlan plan = service.Plan;
            HotfixHeading.Text = labels.Title;
            FeaturesLabel.Text = labels.Features;
            BetaLabel.Text = labels.Beta;
            PatchNotice.Text = labels.Notice;
            DeviceLabel.Text = labels.Device;
            DeviceCode.Text = service.Code ?? "—";
            CopyButton.IsEnabled = service.Ready;
            HotfixEnabled.IsChecked = service.Settings.Enabled;
            FeaturesEnabled.IsChecked = service.Settings.Features;
            BetaEnabled.IsChecked = service.Settings.Beta;
            HotfixEnabled.IsEnabled = service.Ready && !service.Saving;
            FeaturesEnabled.IsEnabled = BetaEnabled.IsEnabled = HotfixEnabled.IsEnabled && service.Settings.Enabled;
            AutomationProperties.SetName(HotfixEnabled, labels.Title);
            AutomationProperties.SetName(FeaturesEnabled, labels.Features);
            AutomationProperties.SetName(BetaEnabled, labels.Beta);
            AutomationProperties.SetName(VersionCard, labels.Check);
            CheckingBar.IsVisible = CheckingBar.IsIndeterminate = service.Busy;
            CheckIcon.IsVisible = !service.Busy && service.CanScan;
            VersionCard.IsHitTestVisible = CheckButton.IsEnabled = service.CanScan && !service.Busy;
            CheckCaption.Text = service.Busy ? labels.Checking : service.CanScan ? labels.Check : labels.Title;
            CheckButton.Content = service.Busy ? labels.Checking : labels.Check;
            string status = !service.Settings.Enabled ? labels.Off : service.Busy ? labels.Checking :
                service.Failed ? labels.Failure : !service.CanScan || service.Revision == 0 ? labels.Waiting : $"{labels.Verified} · r{service.Revision}";
            PatchSummary.Text = $"{status} · {labels.Active} {plan.Entries.Length}";
            List<string> details = [PatchSummary.Text];
            if (service.Ready) details.Add($"{service.Rid} · {service.Version}");
            if (service.LastCheck is { } time && service.Revision > 0) details.Add($"r{service.Revision} · {time:g}");
            details.AddRange(plan.Entries.Select(entry => $"{entry.Id} · {entry.Title}"));
            foreach (BetaRequirement blocked in plan.Blocked)
            {
                details.Add($"{blocked.Entry.Id} · {blocked.Entry.Title}");
                if (blocked.NeedsVersion) details.Add($"{labels.Version}: {blocked.Entry.MinVersion}");
                if (blocked.Missing.Length > 0) details.Add($"{labels.Requires}: {string.Join(", ", blocked.Missing)}");
            }
            PatchDetails.Text = string.Join('\n', details);
            RefreshAppUpdate(service);
        }

        private void OnVersionCardClick(object? sender, RoutedEventArgs e) => HotfixService.Current.CheckNow();

        private async void OnPreferencesClick(object? sender, RoutedEventArgs e)
        {
            HotfixSettings value = new(HotfixEnabled.IsChecked == true, FeaturesEnabled.IsChecked == true, BetaEnabled.IsChecked == true);
            if (!await HotfixService.Current.ConfigureAsync(value)) ToastService.Enqueue(HotfixText.Current.SaveError);
        }

        private async void OnCopyClick(object? sender, RoutedEventArgs e)
        {
            if (HotfixService.Current.Code is not string code) return;
            bool copied = await ServiceHub.ClipboardService.SetTextAsync(code);
            ToastService.Enqueue(copied ? HotfixText.Current.Copied : L.S("ErrorDialog.CopyFailed"));
        }

        /// <summary>预留规格卡片的点击入口。</summary>
        private void OnCardClick(object? sender, RoutedEventArgs e)
        {
        }
    }
}
