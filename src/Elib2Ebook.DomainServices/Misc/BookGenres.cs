using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Elib2Ebook.DomainServices.Misc;

/// <summary>Сохраняет исходные названия; классификация FB2 только по точному известному соответствию.</summary>
public static class BookGenres
{
    // Проверенные коды из схемы автора FB2: https://github.com/gribuser/fb2/blob/master/FictionBookGenres.xsd
    // Неизвестный код/название остаётся исходным ключевым словом, а не новым значением enum FB2.
    private static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
    {
        "adventure", "adv_animal", "adv_geo", "adv_history", "adv_maritime", "adv_western",
        "antique", "antique_ant", "antique_east", "antique_european", "antique_myths", "antique_russian",
        "child_adv", "child_det", "child_education", "child_prose", "child_sf", "child_tale", "child_verse", "children",
        "comp_db", "comp_hard", "comp_osnet", "comp_programming", "comp_soft", "comp_www", "computers",
        "det_action", "det_classic", "det_crime", "det_espionage", "det_hard", "det_history", "det_irony", "det_police", "det_political", "detective",
        "dramaturgy", "poetry", "thriller", "love_contemporary", "love_detective", "love_erotica", "love_fantasy", "love_history", "love_sf", "love_short",
        "prose_classic", "prose_counter", "prose_history", "prose_military", "prose_rus_classic", "prose_su_classics",
        "nonf_biography", "nonf_criticism", "nonf_publicism", "nonfiction",
        "ref_dict", "ref_encyc", "ref_guide", "ref_ref", "reference", "religion", "religion_esoterics", "religion_rel", "religion_self",
        "sci_biology", "sci_chem", "sci_culture", "sci_history", "sci_juris", "sci_linguistic", "sci_math", "sci_medicine", "sci_philosophy", "sci_phys", "sci_politics", "sci_religion", "sci_tech", "science",
        "sf", "sf_action", "sf_cyberpunk", "sf_detective", "sf_fantasy", "sf_heroic", "sf_history", "sf_horror", "sf_humor", "sf_social", "sf_space",
        "home", "home_cooking", "home_crafts", "home_diy", "home_entertain", "home_garden", "home_health", "home_pets", "home_sex", "home_sport",
        "humor", "humor_anecdote", "humor_fantasy", "humor_prose", "humor_verse", "city_fantasy", "historical_fantasy", "popadanec", "unrecognised"
    };
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Фэнтези"] = "sf_fantasy", ["Фантастика"] = "sf", ["Научная фантастика"] = "sf",
        ["Любовная фантастика"] = "love_sf", ["Любовное фэнтези"] = "love_fantasy",
        ["Современные любовные романы"] = "love_contemporary", ["Исторические любовные романы"] = "love_history",
        ["Детектив"] = "detective", ["Детективы"] = "detective", ["Триллер"] = "thriller", ["Триллеры"] = "thriller",
        ["Приключения"] = "adventure", ["Поэзия"] = "poetry", ["Драматургия"] = "dramaturgy",
        ["Юмор"] = "humor", ["Биографии и мемуары"] = "nonf_biography", ["Городское фэнтези"] = "city_fantasy"
    };

    public static string[] Normalize(IEnumerable<string> genres)
        => (genres ?? []).Select(Clean).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static string[] Fb2Codes(IEnumerable<string> genres)
    {
        var values = Normalize(genres).Select(value => Codes.Contains(value) ? value : Names.GetValueOrDefault(value))
            .Where(value => value != null).Distinct(StringComparer.Ordinal).ToArray();
        return values.Length > 0 ? values : ["unrecognised"];
    }

    private static string Clean(string value)
    {
        var text = new StringBuilder();
        foreach (var rune in WebUtility.HtmlDecode(value ?? "").EnumerateRunes())
            if (rune.Value is 0x9 or 0xA or 0xD or >= 0x20 and <= 0xD7FF
                or >= 0xE000 and <= 0xFFFD or >= 0x10000 and <= 0x10FFFF) text.Append(rune.ToString());
        return Regex.Replace(text.ToString(), @"\s+", " ").Trim();
    }
}
