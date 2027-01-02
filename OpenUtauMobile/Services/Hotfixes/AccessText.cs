using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;

namespace OpenUtauMobile.Services.Hotfixes;

/// <summary>限制原因来自签名补丁，其余文案使用应用语言。</summary>
internal sealed record AccessText(string Heading, string Reason, string Exit, string Export, string Cancel,
    string Saved, string Empty, string Failed, string AudioNotice, string ScreenNotice, string InstallNotice)
{
    /// <summary>没有系统标识时仍可能有本地安装码；欢迎页和关于页始终说明实际可用的水印。</summary>
    internal string Notice => $"{AudioNotice}\n{(MobileUpdatePlatform.ScreenIdentifier != null ? ScreenNotice : InstallNotice)}";

    internal static AccessText Current => LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) switch
    {
        "en" => new("You’ve been blocked from using this app", "Reason: ", "I understand, exit", "Export projects and singers",
            "Cancel export", "Backup saved. You can now exit.", "No projects or singers found.",
            "Could not complete the backup. Check storage and permissions, then try again.",
            "Project playback and audio exports (mixdowns, tracks, vocals and backing) carry an audio watermark. Others can read the app’s device code from recordings or exported files. Watermarking runs locally and uploads neither the code nor the audio.",
            "The app derives the code and screen watermark separately from Android ID on this device. Both usually survive clearing data or reinstalling with the same user and signing key, but may change after a factory reset. The screenshot watermark can be used to restrict access. It contains no device code. A short hash in the audio watermark allows comparison with screenshots.",
            "No system ID is available, so there’s no screen watermark. The app uses a local code for this installation, which may change after clearing data or reinstalling. Without a valid code, no audio watermark is added."),
        "ja" => new("このアプリの使用は禁止されています", "理由：", "確認して終了", "プロジェクトと音源をエクスポート",
            "エクスポートを中止", "保存しました。アプリを終了できます。", "プロジェクトや音源がありません。",
            "保存できませんでした。空き容量と権限を確認して再試行してください。",
            "プロジェクトの再生音と書き出した音声（ミックス、各トラック、分離したボーカルや伴奏）には電子透かしが入ります。録音や書き出したファイルから第三者がアプリの端末コードを読み取れます。透かしは端末内で生成し、コードや音声はアップロードしません。",
            "端末コードと画面の透かしは端末内で Android ID から別々に生成します。データの消去や同じユーザーによる同じ署名のアプリの再インストールでは通常変わりませんが、端末の初期化で変わる場合があります。スクリーンショットの透かしに端末コードは含まれませんが、利用制限に使えます。音声に含まれる短いハッシュ値で画面の透かしと照合できます。",
            "システム ID を利用できないため、画面には透かしを入れません。このインストール固有の端末コードは、データの消去や再インストールで変わる場合があります。有効なコードがなければ音声にも透かしを入れません。"),
        "ru" => new("Вам запрещено пользоваться приложением", "Причина: ", "Понятно, выйти", "Экспортировать проекты и голоса",
            "Отменить экспорт", "Копия сохранена. Можно выйти.", "Нет проектов или голосов.",
            "Не удалось завершить экспорт. Проверьте права и свободное место.",
            "При воспроизведении проекта и экспорте аудио (микса, дорожек, вокала и аккомпанемента) добавляется водяной знак. Из записи или файла другие люди могут извлечь код устройства, используемый приложением. Знак создаётся локально, без отправки кода или аудио на сервер.",
            "Код и экранный знак создаются на устройстве независимо друг от друга на основе Android ID. Обычно они сохраняются при очистке данных и переустановке с той же подписью для того же пользователя, но могут измениться после сброса до заводских настроек. Знак на снимке экрана не содержит код, но позволяет ограничить доступ. Короткий хеш в аудио позволяет сверить его со снимком экрана.",
            "Системный идентификатор недоступен, поэтому на экране нет водяного знака. Используется локальный код этой установки. Он может измениться после очистки данных или переустановки. Без действительного кода знак в аудио не добавляется."),
        "uk" => new("Вам заборонено користуватися застосунком", "Причина: ", "Зрозуміло, вийти", "Експортувати проєкти й голоси",
            "Скасувати експорт", "Копію збережено. Можна вийти.", "Немає проєктів або голосів.",
            "Не вдалося завершити експорт. Перевірте дозволи й вільне місце.",
            "Під час відтворення проєкту й експорту аудіо (міксу, доріжок, вокалу й супроводу) додається водяний знак. Із запису або файлу інші люди можуть зчитати код пристрою, який використовує застосунок. Знак створюється локально, без надсилання коду чи аудіо на сервер.",
            "Код і водяний знак на екрані створюються на пристрої незалежно один від одного на основі Android ID. Зазвичай вони зберігаються після очищення даних чи повторного встановлення з тим самим підписом для того самого користувача, але можуть змінитися після скидання до заводських налаштувань. Знак на знімку екрана не містить коду, але дає змогу обмежити доступ. Короткий хеш в аудіо дає змогу зіставити його зі знімком екрана.",
            "Системний ідентифікатор недоступний, тому на екрані немає водяного знака. Використовується локальний код цього встановлення. Він може змінитися після очищення даних або перевстановлення. Без дійсного коду знак до аудіо не додається."),
        _ => new("你已被禁止使用软件", "原因：", "我已知晓，退出", "导出工程文件和歌姬", "取消导出",
            "备份已保存，可以退出软件。", "未找到可导出的工程文件或歌姬。", "备份未完成，请检查存储空间和文件权限后重试。",
            "工程播放和导出音频（缩混、分轨及直接导出的人声、伴奏）会带有音频水印。他人可从录音或导出文件中读出应用设备码。水印在本机生成，不上传设备码或音频。",
            "应用在本机用 Android ID 分别生成设备码和画面水印。清除应用数据或在同一用户下重装同签名应用后，两者通常不变；恢复出厂设置后可能改变。截图水印不含设备码，但可用于限制本机使用。音频水印还包含画面标识的短摘要，可与截图比对。",
            "本机没有可用的系统标识，不添加画面水印。应用改用本次安装的本地设备码，清除数据或重装后可能变化。没有有效设备码时，不添加音频水印。")
    };
}
