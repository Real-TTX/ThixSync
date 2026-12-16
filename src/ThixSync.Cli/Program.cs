using System.Globalization;
using System.Text;
using ThixSync.Cli;

// thixsync-cli: the command line of ThixSync (CliApp). UTF-8 out, so umlauts, "→" and the progress bar look right in every
// terminal and in redirected files.
try
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (IOException)
{
    // no console at all (a service, a scheduled task): the output goes to files, the default encoding stays
}

// The command line speaks German whatever the system (MatDesign docs/LANGUAGES.md: its output is not part of the languages of the window):
// the texts of the core library it prints (CoreLanguage) and their numbers follow this culture.
var german = CultureInfo.GetCultureInfo("de-DE");
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = german;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = german;

return await CliApp.RunAsync(args, CliHost.ForConsole());
