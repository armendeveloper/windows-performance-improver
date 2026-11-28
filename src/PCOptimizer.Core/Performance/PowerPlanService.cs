using System.Text.RegularExpressions;
using PCOptimizer.Core.Abstractions;

namespace PCOptimizer.Core.Performance;

public sealed record PowerPlan(Guid Id, string Name, bool IsActive);

/// <summary>Reads and switches power plans through powercfg.exe.</summary>
public sealed partial class PowerPlanService
{
    public static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    private readonly ICommandRunner _commands;
    private readonly string _powercfg;
    private readonly IActionLog _log;

    public PowerPlanService(ICommandRunner commands, string powercfgPath, IActionLog log)
    {
        _commands = commands;
        _powercfg = powercfgPath;
        _log = log;
    }

    [GeneratedRegex(@"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s+\((.*?)\)\s*(\*)?\s*$", RegexOptions.Multiline)]
    private static partial Regex PlanLine();

    /// <summary>Parses `powercfg /list`. Works on localized Windows because it keys off the GUID, not the label.</summary>
    public static IReadOnlyList<PowerPlan> Parse(string output) =>
        PlanLine().Matches(output)
            .Select(m => new PowerPlan(Guid.Parse(m.Groups[1].Value), m.Groups[2].Value.Trim(), m.Groups[3].Success))
            .ToList();

    public async Task<IReadOnlyList<PowerPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var result = await _commands.RunAsync(_powercfg, new[] { "/list" }, cancellationToken).ConfigureAwait(false);
        return result.Success ? Parse(result.StdOut) : Array.Empty<PowerPlan>();
    }

    public async Task<string?> SetActiveAsync(Guid planId, CancellationToken cancellationToken = default)
    {
        var result = await _commands.RunAsync(_powercfg, new[] { "/setactive", planId.ToString() }, cancellationToken).ConfigureAwait(false);
        if (result.Success)
        {
            _log.Write(LogKind.Applied, "Power", $"active power plan set to {planId}");
            _log.Flush();
            return null;
        }

        var error = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut.Trim() : result.StdErr.Trim();
        _log.Write(LogKind.Error, "Power", $"powercfg /setactive {planId} failed: {error}");
        _log.Flush();
        return string.IsNullOrEmpty(error) ? $"powercfg exited with code {result.ExitCode}" : error;
    }
}
