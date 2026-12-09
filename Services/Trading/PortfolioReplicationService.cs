#nullable enable

using QuantResearchAgent.Services.Portfolio;

namespace QuantResearchAgent.Services.Trading;

public sealed record ReplicationSourceItem(
    string SourceSymbol,
    double Quantity,
    double MarketPrice,
    string Currency);

public sealed record ReplicationPlanLine(
    string SourceSymbol,
    string? TargetSymbol,
    double Quantity,
    double SourcePrice,
    string SourceCurrency,
    double? FxRate,
    double? TargetNotional,
    bool Included,
    string? ExcludeReason = null);

public sealed record ReplicationPlan(
    string TargetCurrency,
    double TargetAvailableCash,
    double RequiredCapital,
    bool HasSufficientCapital,
    List<ReplicationPlanLine> Lines);

public sealed record ReplicationExecutionResult(
    int AttemptedCount,
    int ExecutedCount,
    int ExcludedCount,
    List<string> Failures);

/// <summary>
/// Live -> Paper portfolio replication planner/executor modeled on Fincept's PortfolioReplicationService.h:
/// - Explicitly excludes unmapped symbols or missing FX rates (never assumes 1:1!)
/// - Checks target paper cash sufficiency before execution
/// </summary>
public sealed class PortfolioReplicationService
{
    public ReplicationPlan BuildPlan(
        IReadOnlyList<ReplicationSourceItem> sourceItems,
        Func<string, string?> symbolResolver,
        IReadOnlyDictionary<string, double> fxRatesToTarget,
        string targetCurrency,
        double targetAvailableCash)
    {
        var (normTarget, targetMinor) = PortfolioLedgerEngine.NormalizeMinorUnit(targetCurrency);
        var lines = new List<ReplicationPlanLine>(sourceItems.Count);
        double required = 0;

        foreach (var item in sourceItems)
        {
            var targetSym = symbolResolver(item.SourceSymbol);
            if (string.IsNullOrWhiteSpace(targetSym))
            {
                lines.Add(new ReplicationPlanLine(
                    item.SourceSymbol, null, item.Quantity, item.MarketPrice, item.Currency,
                    null, null, Included: false, ExcludeReason: "Unmapped symbol"));
                continue;
            }

            if (item.Quantity <= 0 || item.MarketPrice <= 0 || !double.IsFinite(item.Quantity) || !double.IsFinite(item.MarketPrice))
            {
                lines.Add(new ReplicationPlanLine(
                    item.SourceSymbol, targetSym, item.Quantity, item.MarketPrice, item.Currency,
                    null, null, Included: false, ExcludeReason: "Invalid quantity or market price"));
                continue;
            }

            var (normSrc, srcMinor) = PortfolioLedgerEngine.NormalizeMinorUnit(item.Currency);
            double? fxRate;
            if (string.Equals(normSrc, normTarget, StringComparison.OrdinalIgnoreCase))
            {
                fxRate = srcMinor / targetMinor;
            }
            else if (fxRatesToTarget.TryGetValue(normSrc, out double rate) && double.IsFinite(rate) && rate > 0)
            {
                fxRate = rate * srcMinor;
            }
            else
            {
                lines.Add(new ReplicationPlanLine(
                    item.SourceSymbol, targetSym, item.Quantity, item.MarketPrice, item.Currency,
                    null, null, Included: false, ExcludeReason: $"Missing FX rate from '{item.Currency}' to '{normTarget}'"));
                continue;
            }

            double notional = item.Quantity * item.MarketPrice * fxRate.Value;
            required += notional;

            lines.Add(new ReplicationPlanLine(
                item.SourceSymbol, targetSym, item.Quantity, item.MarketPrice, item.Currency,
                fxRate, notional, Included: true));
        }

        return new ReplicationPlan(
            TargetCurrency: normTarget,
            TargetAvailableCash: targetAvailableCash,
            RequiredCapital: required,
            HasSufficientCapital: targetAvailableCash + 1e-6 >= required,
            Lines: lines);
    }

    public async Task<ReplicationExecutionResult> ExecutePlanAsync(
        ReplicationPlan plan,
        Func<ReplicationPlanLine, CancellationToken, Task<bool>> placePaperOrder,
        CancellationToken ct = default)
    {
        var included = plan.Lines.Where(l => l.Included).ToList();
        int excluded = plan.Lines.Count - included.Count;
        int executed = 0;
        var failures = new List<string>();

        foreach (var line in included)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await placePaperOrder(line, ct)) executed++;
                else failures.Add($"{line.TargetSymbol}: paper order returned false");
            }
            catch (Exception ex)
            {
                failures.Add($"{line.TargetSymbol}: {ex.Message}");
            }
        }

        return new ReplicationExecutionResult(included.Count, executed, excluded, failures);
    }
}
