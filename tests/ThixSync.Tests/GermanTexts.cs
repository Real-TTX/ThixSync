using System.Globalization;
using System.Runtime.CompilerServices;

namespace ThixSync.Tests;

/// <summary>The tests read the German texts, on a German computer and on the English runners of CI alike (MatDesign docs/LANGUAGES.md, section 6).</summary>
internal static class GermanTexts
{
    [ModuleInitializer]
    internal static void Pin()
    {
        var german = CultureInfo.GetCultureInfo("de-DE");
        CultureInfo.DefaultThreadCurrentUICulture = german;
        CultureInfo.CurrentUICulture = german;
        // the formats of the tests are German too (a German program on a US system writes 29.99: the tests compare 29,99)
        CultureInfo.DefaultThreadCurrentCulture = german;
        CultureInfo.CurrentCulture = german;
    }
}
