using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>与首页相同，按应用语言生成窄屏短文案，不将应用分发与策略检查混为一谈。</summary>
internal sealed record HotfixText(string Title, string Check, string Syncing, string Checking, string Waiting,
    string Failure, string Verified, string Active, string Features, string Beta, string Version,
    string Requires, string Device, string Copied, string SaveError, string Notice)
{
    internal static HotfixText Current => LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) switch
    {
        "en" => new("Hotfixes", "Check hotfixes", "Syncing hotfixes", "Checking hotfixes…", "Waiting for setup",
            "Check incomplete", "Verified catalog", "Active", "New features", "Join beta", "Minimum version",
            "Requires", "Local device code", "Device code copied", "Could not save settings",
            "Hotfixes are always on. The app checks every 10 minutes in the foreground and applies verified fixes automatically. Android app upgrades require confirmation. Regional rules may check your public IP. Hotfix checks never send your device code."),
        "ja" => new("修正パッチ", "パッチを確認", "パッチを同期中", "パッチを確認中…", "初期設定を待機中",
            "確認が未完了です", "検証済み一覧", "適用中", "新機能", "ベータに参加", "最低バージョン",
            "必要なパッチ", "端末コード", "端末コードをコピーしました", "設定を保存できませんでした",
            "修正パッチは常に有効です。使用中は10分ごとに確認し、検証済みの修正を自動で適用します。Android のアプリ更新には確認が必要です。地域条件がある場合のみ公開 IP を確認します。パッチの確認時に端末コードは送信しません。"),
        "ru" => new("Исправления", "Проверить патчи", "Синхронизация патчей", "Проверка…", "Ожидание настройки",
            "Проверка не завершена", "Проверенный список", "Активно", "Новые функции", "Бета-тест", "Минимальная версия",
            "Требуется", "Код устройства", "Код скопирован", "Не удалось сохранить настройки",
            "Исправления всегда включены. Активное приложение проверяет их каждые 10 минут и автоматически применяет проверенные исправления. Обновление Android-приложения требует подтверждения. Для региональных правил определяется внешний IP. При проверке патчей код устройства не передаётся."),
        "uk" => new("Виправлення", "Перевірити патчі", "Синхронізація патчів", "Перевірка…", "Очікування налаштування",
            "Перевірку не завершено", "Перевірений список", "Активні", "Нові функції", "Бета-тест", "Мінімальна версія",
            "Потрібно", "Код пристрою", "Код скопійовано", "Не вдалося зберегти налаштування",
            "Виправлення завжди ввімкнено. Активний застосунок перевіряє їх кожні 10 хвилин і автоматично застосовує перевірені виправлення. Оновлення Android-застосунку потребує підтвердження. Для регіональних правил визначається зовнішня IP-адреса. Під час перевірки патчів код пристрою не передається."),
        _ => new("热更新", "检查热更新", "正在同步补丁", "正在检查补丁…", "等待完成引导", "检查未完成",
            "已验证清单", "已启用", "新功能", "参与内测", "最低版本", "缺少依赖", "本机设备码", "已复制设备码", "设置保存失败",
            "热更新始终开启。应用在前台时每 10 分钟检查一次，自动应用已验证的修复。Android 整包升级需确认安装。仅在地区或网段规则需要时查询公网出口。检查热更新时不上传设备码。")
    };
}
