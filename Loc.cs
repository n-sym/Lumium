using Terraria.Localization;

namespace RadianceCascadesTML;

/// <summary>
/// Single lookup path for every user-visible string in the mod.
///
/// Every call site passes the English text as a fallback, so a key that is missing from
/// the current culture - or from en-US while a row is being added - renders something
/// readable instead of "Mods.RadianceCascadesTML.UI.Rows.Whatever.Label". Keys live in
/// <c>Localization/*_Mods.RadianceCascadesTML.hjson</c>; <c>tools/l10n_check.py</c> keeps
/// the cultures and the C# keys in sync.
///
/// Lookups happen at draw time, so switching the language in the tModLoader menu takes
/// effect immediately without a reload.
/// </summary>
internal static class Loc
{
    private const string Prefix = "Mods.RadianceCascadesTML.";

    public static string Tr(string key, string fallback)
    {
        string fullKey = Prefix + key;
        return Language.Exists(fullKey) ? Language.GetTextValue(fullKey) : fallback;
    }

    public static string Tr(string key, string fallback, params object[] args)
    {
        string fullKey = Prefix + key;
        return Language.Exists(fullKey)
            ? Language.GetTextValue(fullKey, args)
            : string.Format(fallback, args);
    }
}
