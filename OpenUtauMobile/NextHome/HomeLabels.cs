using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;

namespace OpenUtauMobile.NextHome;

/// <summary>首页新增的模板和轨道名称。沿用应用的语言解析规则，返回首页时重新取值。</summary>
public sealed record HomeLabels(string NewProject, string OpenProject, string StartFromTemplate,
    string MyTemplates, string Manage, string Duet, string Waltz, string Melody, string Harmony)
{
    /// <summary>按当前语言生成短标题，兼顾窄屏按键和工程内的轨道名。</summary>
    public static HomeLabels Current => LocalizationManager.ResolveLanguagePreference(Preferences.Default.Language) switch
    {
        "ja" => new("新規作成", "開く", "テンプレートから作成", "マイテンプレート", "管理",
            "二声のハーモニー", "ワルツの旋律", "メロディー", "ハーモニー"),
        "en" => new("New project", "Open project", "Start from a template", "My templates", "Manage",
            "Two-part harmony", "Waltz melody", "Melody", "Harmony"),
        "ru" => new("Создать", "Открыть", "Создать из шаблона", "Мои шаблоны", "Изменить",
            "Двухголосие", "Мелодия вальса", "Мелодия", "Гармония"),
        "uk" => new("Створити", "Відкрити", "Створити із шаблону", "Мої шаблони", "Змінити",
            "Двоголосся", "Мелодія вальсу", "Мелодія", "Гармонія"),
        _ => new("新建工程", "打开工程", "从模板开始", "我的模板", "管理",
            "二声部和声", "圆舞曲旋律", "主旋律", "和声"),
    };
}
