using ThixSync.Core.Business;
using ThixSync.Core.Models;

namespace ThixSync.Cli;

/// <summary>restore: files of a backup back to their place or elsewhere (<see cref="RestoreService"/>, docs/MAIL.md section 7).</summary>
internal static class RestoreCommands
{
    public static async Task<int> Restore(CliContext context)
    {
        var job = Lookup.Job(context.Arguments[0]);
        var command = context.Command;
        var pair = command.Number("pair", 1, 1, Math.Max(1, job.Pairs.Count)) - 1;
        var paths = context.Arguments.Count > 1 ? context.Arguments.Skip(1).ToList() : [""];
        var stamp = command.Value("version");
        var existing = command.Value("existing") switch
        {
            null or "skip" => RestoreExisting.Skip,
            "copy" => RestoreExisting.KeepBoth,
            "replace" => RestoreExisting.Replace,
            var other => throw new UsageException($"--existing erwartet skip, copy oder replace, nicht „{other}“.", "restore"),
        };

        Guid? targetId = null;
        var targetFolder = "";
        if (command.Value("to") is { } to)
        {
            var colon = to.IndexOf(':', StringComparison.Ordinal);
            var name = colon < 0 ? to : to[..colon];
            if (colon == 1 && OperatingSystem.IsWindows())
            {
                throw new UsageException("--to erwartet <verbindung>:<ordner>, z. B. „Dieser Computer:C:\\Wiederhergestellt“.", "restore");
            }

            targetId = Lookup.Connection(name).Id;
            targetFolder = colon < 0 ? "" : to[(colon + 1)..];
        }

        var request = new RestoreRequest
        {
            JobId = job.Id,
            Items = [.. paths.Select(path => new RestoreSelection(pair, path.Trim('/'), stamp))],
            TargetConnectionId = targetId,
            TargetFolder = targetFolder,
            Existing = existing,
            PreviewOnly = command.Has("preview"),
            Trigger = RunTrigger.Restore,
        };
        if (!context.Json)
        {
            context.Out.WriteLine(request.PreviewOnly ? $"Vorschau der Wiederherstellung aus „{job.Name}“ …" : $"Stelle aus „{job.Name}“ wieder her …");
        }

        using var cancellation = new CancellationTokenSource();
        using var cancelKey = context.Host.OnCancelKey(cancellation.Cancel);
        var result = await RestoreService.RestoreAsync(request, null, cancellation.Token);
        if (context.Json)
        {
            CliOutput.WriteJson(context.Out, new RestoreJson(Lookup.ShortId(result.Run.Id), result.Run.Outcome.ToString(), result.Run.Summary,
                [.. result.Steps.Select(step => new RestoreStepJson(step.PairIndex + 1, step.From, step.To, step.Size, step.What))]));
        }
        else
        {
            CliOutput.WriteTable(context.Out, ["Datei", "Größe", "Was"],
                [.. result.Steps.Select(step => (IReadOnlyList<string>)[step.To, CliFormat.Bytes(step.Size), step.What])]);
            context.Out.WriteLine(result.Run.Summary);
        }

        return result.Run.Outcome switch
        {
            RunOutcome.Success or RunOutcome.Analysed => ExitCodes.Success,
            RunOutcome.Warnings => ExitCodes.Warnings,
            RunOutcome.Cancelled => ExitCodes.Cancelled,
            _ => ExitCodes.Failed,
        };
    }
}

internal sealed record RestoreJson(string Run, string Outcome, string Summary, IReadOnlyList<RestoreStepJson> Steps);

internal sealed record RestoreStepJson(int Pair, string From, string To, long Size, string What);
