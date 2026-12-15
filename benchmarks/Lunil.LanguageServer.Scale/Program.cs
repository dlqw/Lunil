using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lunil.LanguageServer;

var profileName = args.FirstOrDefault(argument => argument.StartsWith("--profile=", StringComparison.Ordinal))?
    .Split('=', 2)[1] ?? "smoke";
var profile = profileName switch
{
    "smoke" => new Profile(100, 20, 150, 100, 500, 2_000),
    "1m" => new Profile(1_000, 1_000, 1_500, 100, 500, 2_000),
    "10m" => new Profile(10_000, 1_000, 1_500, 100, 500, 2_000),
    "L" => new Profile(20_000, 50, 150, 100, 500, 2_000),
    _ => throw new ArgumentException($"Unknown profile '{profileName}'."),
};

using var workspace = new LanguageServerWorkspace();
workspace.Initialize([]);
var documents = Enumerable.Range(0, profile.ModuleCount).Select(index =>
{
    var uri = new Uri("file:///module" + index.ToString("D5", System.Globalization.CultureInfo.InvariantCulture) +
        ".lua");
    return new LspTextDocument(uri, 1, Encoding.UTF8.GetBytes(CreateSource(index, profile.LinesPerModule)), isOpen: index == 0);
}).ToArray();
workspace.LoadDocumentsForScale(documents);
var service = new LuaLanguageService(workspace);
var interactiveUri = documents[0].Uri;
var parameters = JsonSerializer.SerializeToElement(new
{
    textDocument = new { uri = interactiveUri.AbsoluteUri },
    position = new { line = 2, character = 33 },
    context = new { includeDeclaration = true },
});
var renameParameters = JsonSerializer.SerializeToElement(new
{
    textDocument = new { uri = interactiveUri.AbsoluteUri },
    position = new { line = 2, character = 33 },
    newName = "capturedValue",
});

var total = Stopwatch.StartNew();
var background = workspace.ReindexNowAsync(CancellationToken.None);
var diagnosticTimer = Stopwatch.StartNew();
_ = await workspace.GetAnalysisAsync(interactiveUri, CancellationToken.None);
diagnosticTimer.Stop();
var interactive = new List<double>();
for (var iteration = 0; iteration < 30; iteration++)
{
    var timer = Stopwatch.StartNew();
    _ = await service.CompletionAsync(parameters, CancellationToken.None);
    _ = await service.HoverAsync(parameters, CancellationToken.None);
    timer.Stop();
    interactive.Add(timer.Elapsed.TotalMilliseconds);
}

var referencesTimer = Stopwatch.StartNew();
_ = await service.ReferencesAsync(parameters, CancellationToken.None);
referencesTimer.Stop();
var renameTimer = Stopwatch.StartNew();
_ = await service.RenameAsync(renameParameters, CancellationToken.None);
renameTimer.Stop();
await background;
total.Stop();

var diagnosticsMs = diagnosticTimer.Elapsed.TotalMilliseconds;
var interactiveP95 = Percentile(interactive, 0.95);
var referencesMs = referencesTimer.Elapsed.TotalMilliseconds;
var renameMs = renameTimer.Elapsed.TotalMilliseconds;
var snapshot = workspace.GetSnapshot() ?? throw new InvalidOperationException("Background index did not complete.");
if (snapshot.Modules.Length != profile.ModuleCount) throw new InvalidOperationException("Incomplete workspace.");
var search = Stopwatch.StartNew();
_ = service.WorkspaceSymbols("run", 32);
search.Stop();
var edit = Stopwatch.StartNew();
var replacement = documents[0].Text.Replace("M.run(", "M.changed(", StringComparison.Ordinal);
if (!workspace.Change(interactiveUri, 2, [new LspTextChange(null, replacement)]))
{
    throw new InvalidOperationException("Document change was rejected.");
}

await workspace.WaitForWorkspaceSettledAsync();
edit.Stop();
if (service.WorkspaceSymbols("changed", 1).AsArray().Count != 1)
{
    throw new InvalidOperationException("Updated export was missing.");
}

Console.WriteLine(
    $"lsp_scale profile={profileName},modules={profile.ModuleCount},lines={profile.ModuleCount * profile.LinesPerModule}," +
    $"diagnostics_ms={diagnosticsMs:F3},interactive_p95_ms={interactiveP95:F3}," +
    $"references_first_batch_ms={referencesMs:F3},rename_plan_ms={renameMs:F3}," +
    $"indexed_references={snapshot.Metrics.IndexedReferenceCount},elapsed_ms={total.Elapsed.TotalMilliseconds:F3}," +
    $"search_ms={search.Elapsed.TotalMilliseconds:F3},edit_ms={edit.Elapsed.TotalMilliseconds:F3}," +
    $"peak_bytes={Process.GetCurrentProcess().PeakWorkingSet64}," +
    $"managed_bytes={GC.GetTotalMemory(true)},working_set_bytes={Process.GetCurrentProcess().WorkingSet64}");

if (diagnosticsMs > profile.DiagnosticsLimitMs || interactiveP95 > profile.InteractiveLimitMs ||
    referencesMs > profile.ReferencesLimitMs || renameMs > profile.RenameLimitMs)
{
    throw new InvalidOperationException("One or more LSP latency gates were exceeded.");
}

static string CreateSource(int moduleIndex, int lines)
{
    var builder = new StringBuilder(lines * 48);
    if (lines == 1_000)
    {
        // Groups of eight keep real static dependencies without creating one
        // long serial chain. Every module has 20 functions and 220 branches.
        builder.AppendLine("local captured = 1");
        builder.AppendLine("local M = {}");
        builder.AppendLine("function M.run(value) return value + captured end");
        builder.AppendLine(moduleIndex % 8 == 0 ? "local dep = math" :
            FormattableString.Invariant($"local dep = require('module{moduleIndex - 1:D5}')"));
        for (var j = 0; j < 20; j++)
        {
            builder.Append("function M.calc").Append(j).AppendLine("(a, b)");
            builder.Append("  local total = a + b + ").Append(moduleIndex + j).AppendLine();
            for (var step = 1; step <= 11; step++)
            {
                builder.Append("  if total > ").Append(step).AppendLine(" then");
                builder.Append("    total = total - ").Append(step).AppendLine();
                builder.AppendLine("  end");
                builder.Append("  total = total + ").Append(moduleIndex + step).AppendLine();
            }

            builder.AppendLine("  return total");
            builder.AppendLine("end");
            builder.AppendLine();
        }

        builder.AppendLine(moduleIndex % 8 == 0 ? "M.value = dep.max(1,2)" : "M.value = dep.calc1(1,2)");
        for (var line = 985; line < lines - 1; line++) builder.AppendLine("-- padding");
        builder.AppendLine("return M");
        return builder.ToString();
    }

    builder.AppendLine("local captured = 1");
    builder.AppendLine("local M = {}");
    builder.AppendLine("function M.run(value) return value + captured end");
    if (moduleIndex > 0)
    {
        builder.Append("local previous = require('module").Append((moduleIndex - 1).ToString(
                "D5",
                System.Globalization.CultureInfo.InvariantCulture))
            .AppendLine("')");
        builder.AppendLine("M.previous = previous.run(captured)");
    }

    for (var line = moduleIndex > 0 ? 5 : 3; line < lines - 1; line++)
    {
        builder.Append("local value").Append(line).Append(" = captured + ").Append(line).AppendLine();
    }

    builder.AppendLine("return M");
    return builder.ToString();
}

static double Percentile(List<double> values, double percentile)
{
    values.Sort();
    return values[Math.Clamp((int)Math.Ceiling(values.Count * percentile) - 1, 0, values.Count - 1)];
}

internal sealed record Profile(
    int ModuleCount,
    int LinesPerModule,
    double DiagnosticsLimitMs,
    double InteractiveLimitMs,
    double ReferencesLimitMs,
    double RenameLimitMs);
