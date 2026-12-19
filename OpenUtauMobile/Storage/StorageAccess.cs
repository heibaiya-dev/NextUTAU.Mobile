using System;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Projects;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.Storage;

/// <summary>把首次说明与用户主动授权分开。拒绝时不阻断工程选择、编辑和保存。</summary>
internal static class StorageAccess
{
    /// <summary>在首页只提示一次，先记录用户选择再跳转系统设置，避免进程重启反复询问。</summary>
    internal static async Task OfferOnceAsync()
    {
        if (!OperatingSystem.IsAndroid() || Preferences.Default.StorageAccessPromptShown ||
            ServiceHub.ExternalStorageService is not { } service) return;
        try
        {
            bool request = !service.HasAccess && await OptionConfirmPopupService.ShowAsync(
                L.S("SetupWizard.Step1.Title"), Labels.Explanation,
                [new OptionConfirmOption(L.S("Common.Skip"), "skip", isDefault: true),
                 new OptionConfirmOption(L.S("SetupWizard.Step1.Grant"), "grant", isPrimary: true)]) == "grant";
            Preferences.Default.StorageAccessPromptShown = true;
            try { await PreferencesWriter.Inst.SaveAsync(); }
            catch (Exception error) { Log.Warning(error, "无法保存存储权限提示状态"); }
            if (request) await RequestAsync();
        }
        catch (Exception error)
        {
            Log.Warning(error, "无法显示存储权限提示，保留应用内工作区");
        }
    }

    /// <summary>仅由用户主动触发。授权没有成功时继续使用工作区，可再次尝试。</summary>
    internal static async Task<bool> RequestAsync()
    {
        try
        {
            if (ServiceHub.ExternalStorageService is { } service && await service.RequestAccessAsync())
                return true;
        }
        catch (Exception error)
        {
            Log.Warning(error, "申请设备存储权限失败");
        }
        ToastService.Enqueue(Labels.Denied);
        return false;
    }

    /// <summary>文件选择器内的短操作名称与启动说明使用相同的语言。</summary>
    internal static (string Explanation, string Grant, string Denied, string Workspace, string Device) Labels =>
        LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) switch
        {
            "zh-Hans" => ("要直接打开手机里的工程、音频和声库，或保存到设备目录，请在系统设置中允许文件访问。\n\n可以跳过，继续使用应用内工作区。以后可在文件选择器点「授权访问手机文件」。",
                "授权访问手机文件", "未授权，仍可使用应用内工作区", "切换到应用目录", "切换到手机存储"),
            "ja" => ("端末上のプロジェクトや音声、音源を直接読み書きするには、ファイルへのアクセスを許可してください。スキップしてもアプリ内で作業でき、後でファイル選択画面から許可できます。",
                "端末のファイルへのアクセスを許可", "アプリ内の保存先を使用します", "アプリ内の保存先へ", "端末の保存先へ"),
            "ru" => ("Разрешите доступ к файлам устройства для работы с проектами, аудио и голосовыми банками. Можно пропустить и работать в папке приложения. Доступ можно дать позже при выборе файла.",
                "Разрешить доступ к файлам", "Используется папка приложения", "К папке приложения", "К файлам устройства"),
            "uk" => ("Дозвольте доступ до файлів пристрою для роботи з проєктами, аудіо й голосовими банками. Можна пропустити та працювати в папці застосунку. Доступ можна надати пізніше під час вибору файлу.",
                "Дозволити доступ до файлів", "Використовується папка застосунку", "До папки застосунку", "До файлів пристрою"),
            _ => ("Allow file access to open and save projects, audio and voicebanks directly on your device.\n\nYou can skip this and use the app workspace. To grant access later, use the button in the file picker.",
                "Allow access to device files", "Access not granted. Using the app workspace.", "Switch to app workspace", "Switch to device storage")
        };
}
