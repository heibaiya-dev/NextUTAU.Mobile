using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>安装操作与验证状态，避免将下载完成误报成安装成功。</summary>
internal sealed record AppUpdateText(string Install, string Prompt, string Settings, string Permission,
    string Verify, string Canceled, string Failure, string Stale, string Save, string Requested, string SelectingSource)
{
    internal static AppUpdateText Current => LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) switch
    {
        "en" => new("Download and update", "Android will ask before installing. The app will close during the update.",
            "Open settings", "Allow installs from this app, then return and tap update again.", "Verifying update…",
            "Download canceled", "Could not download or verify the update. Try again.", "Update changed. Check again.",
            "Save your work and finish pending tasks first.", "Installation requested. Confirm in Android.", "Selecting download source…"),
        "ja" => new("ダウンロードして更新", "Android でインストールを確認します。更新時にアプリが終了します。",
            "設定を開く", "このアプリからのインストールを許可し、戻ってもう一度更新してください。", "更新を検証中…",
            "ダウンロードをキャンセルしました", "ダウンロードまたは検証に失敗しました。再試行してください。", "更新が変更されました。再確認してください。",
            "編集を保存して実行中の処理を完了してください。", "Android でインストールを確認してください。", "ダウンロード元を選択中…"),
        "ru" => new("Скачать и обновить", "Android запросит подтверждение. При обновлении приложение закроется.",
            "Открыть настройки", "Разрешите установку из этого приложения, вернитесь и повторите обновление.", "Проверка пакета…",
            "Загрузка отменена", "Ошибка загрузки или проверки. Повторите попытку.", "Обновление изменилось. Проверьте снова.",
            "Сохраните проект и завершите текущие задачи.", "Подтвердите установку в Android.", "Выбор источника загрузки…"),
        "uk" => new("Завантажити й оновити", "Android запитає підтвердження. Під час оновлення застосунок закриється.",
            "Відкрити налаштування", "Дозвольте встановлення з цього застосунку, поверніться й повторіть оновлення.", "Перевірка пакета…",
            "Завантаження скасовано", "Помилка завантаження або перевірки. Спробуйте ще раз.", "Оновлення змінилося. Перевірте ще раз.",
            "Збережіть проєкт і завершіть поточні завдання.", "Підтвердьте встановлення в Android.", "Вибір джерела завантаження…"),
        _ => new("下载并更新", "更新时应用会关闭。下载并校验完成后，请在 Android 系统界面确认安装。",
            "前往设置", "请允许此应用安装更新，返回后再点一次“下载并更新”。", "正在校验安装包和投放状态…",
            "已取消下载", "下载或校验失败，请重试。", "更新已变化或暂不可用，请重新检查。",
            "请先保存编辑并完成进行中的任务。", "已请求安装，请在 Android 系统界面确认。", "正在选择下载源…")
    };
}
