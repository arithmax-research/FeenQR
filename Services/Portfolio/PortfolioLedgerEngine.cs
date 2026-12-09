#nullable enable

namespace QuantResearchAgent.Services.Portfolio;

public enum TaxLotMethod
{
    Fifo,
    Lifo,
    Hifo,
    AverageCost,
    SpecificLot
}

public enum LedgerTxType
{
    Buy,
    Sell,
    Split,
    Dividend,
    Deposit,
    Withdrawal
}

public sealed record LedgerTransaction(
    string Id,
    DateOnly TradeDate,
    string Symbol,
    LedgerTxType Type,
    double Quantity,
    double Price,
    string Currency,
    double Fees = 0.0,
    double Taxes = 0.0,
    double? FxToBase = null,
    double SplitRatio = 1.0,
    string? SpecificLotId = null,
    string? Sector = null,
    string? AssetClass = null,
    string? Country = null);

public sealed record OpenTaxLot(
    string LotId,
    string Symbol,
    DateOnly OpenDate,
    double Quantity,
    double CostPerUnitNative,
    double CostBasisBase,
    string Currency,
    string? Sector = null,
    string? AssetClass = null,
    string? Country = null);

public sealed record RealizedGainRecord(
    string LotId,
    string Symbol,
    DateOnly OpenDate,
    DateOnly CloseDate,
    double Quantity,
    double ProceedsBase,
    double CostBasisBase,
    double RealizedPnlBase,
    int HoldingDays,
    bool IsLongTerm);

public sealed record ExternalCashFlow(DateOnly Date, double AmountBase);

public sealed record LedgerReplayResult(
    List<OpenTaxLot> OpenLots,
    List<RealizedGainRecord> RealizedGains,
    List<ExternalCashFlow> ExternalFlows,
    Dictionary<string, double> CashByCurrency);

public sealed record ValuationLine(
    string Symbol,
    double Quantity,
    double? MarketPriceNative,
    string Currency,
    double? FxToBase,
    double? MarketValueBase,
    double CostBasisBase,
    double? UnrealizedPnlBase,
    bool HasPrice,
    bool HasFx,
    string? Sector = null,
    string? AssetClass = null,
    string? Country = null);

public sealed record PortfolioValuationResult(
    string BaseCurrency,
    double TotalMarketValueBase,
    double TotalCostBasisBase,
    double TotalUnrealizedPnlBase,
    bool Complete,
    List<string> MissingPriceSymbols,
    List<string> MissingFxCurrencies,
    List<ValuationLine> Lines);

public sealed record SubPeriodInput(
    DateOnly StartDate,
    DateOnly EndDate,
    double StartValue,
    double EndValue,
    List<ExternalCashFlow> Flows);

public sealed record ModifiedDietzResult(
    double PeriodReturn,
    bool IsValid,
    bool IsSuspect,
    string? Note = null);

public sealed record PerformanceSummary(
    double CumulativeTwr,
    double? AnnualizedTwr,
    double? Xirr,
    double? Volatility,
    double? SharpeRatio,
    int ObservationCount,
    bool HasSuspectPeriods);

public sealed record AllocationBucket(string Name, double ValueBase, double WeightPct);

public sealed record AllocationSummary(
    Dictionary<string, List<AllocationBucket>> ByDimension,
    double Hhi,
    double EffectiveN,
    double Top1Pct,
    double Top3Pct,
    double Top5Pct);

/// <summary>
/// Institutional multi-currency portfolio ledger, valuation, Modified Dietz TWR, XIRR, and
/// concentration analytics modeled on Fincept's PortfolioLots / Valuation / Performance / Allocation.
/// </summary>
public sealed class PortfolioLedgerEngine
{
    public static (string Currency, double Factor) NormalizeMinorUnit(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency)) return ("USD", 1.0);
        var trimmed = currency.Trim();
        return trimmed switch
        {
            "GBp" or "GBX" => ("GBP", 0.01),
            "ZAc" => ("ZAR", 0.01),
            "ILA" => ("ILS", 0.01),
            _ => (trimmed.ToUpperInvariant(), 1.0)
        };
    }

    private static double ResolveFx(string rawCurrency, string baseCurrency, double? explicitFx)
    {
        var (normCcy, minorFactor) = NormalizeMinorUnit(rawCurrency);
        var (normBase, baseMinorFactor) = NormalizeMinorUnit(baseCurrency);
        if (string.Equals(normCcy, normBase, StringComparison.OrdinalIgnoreCase))
        {
            return minorFactor / baseMinorFactor;
        }
        if (!explicitFx.HasValue || !double.IsFinite(explicitFx.Value) || explicitFx.Value <= 0)
        {
            return double.NaN;
        }
        return explicitFx.Value * minorFactor;
    }

    public LedgerReplayResult ReplayLedger(
        IReadOnlyList<LedgerTransaction> transactions,
        string baseCurrency = "USD",
        TaxLotMethod method = TaxLotMethod.Fifo)
    {
        var (normBase, _) = NormalizeMinorUnit(baseCurrency);

        // Ex-date split ordering: Splits execute BEFORE same-day trades
        var ordered = transactions
            .OrderBy(t => t.TradeDate)
            .ThenBy(t => t.Type == LedgerTxType.Split ? 0 : 1)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .ToList();

        var openLots = new List<OpenTaxLot>();
        var realized = new List<RealizedGainRecord>();
        var externalFlows = new List<ExternalCashFlow>();
        var cashByCurrency = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        void AddCash(string rawCcy, double delta)
        {
            var (ccy, factor) = NormalizeMinorUnit(rawCcy);
            cashByCurrency.TryGetValue(ccy, out double cur);
            cashByCurrency[ccy] = cur + (delta * factor);
        }

        foreach (var tx in ordered)
        {
            var (normCcy, minorFactor) = NormalizeMinorUnit(tx.Currency);
            double fx = ResolveFx(tx.Currency, normBase, tx.FxToBase);

            switch (tx.Type)
            {
                case LedgerTxType.Deposit:
                    AddCash(tx.Currency, tx.Quantity);
                    externalFlows.Add(new ExternalCashFlow(
                        tx.TradeDate,
                        double.IsNaN(fx) ? double.NaN : tx.Quantity * fx));
                    break;

                case LedgerTxType.Withdrawal:
                    AddCash(tx.Currency, -tx.Quantity);
                    externalFlows.Add(new ExternalCashFlow(
                        tx.TradeDate,
                        double.IsNaN(fx) ? double.NaN : -tx.Quantity * fx));
                    break;

                case LedgerTxType.Dividend:
                    double netDivNative = (tx.Quantity * tx.Price) - tx.Fees - tx.Taxes;
                    AddCash(tx.Currency, netDivNative);
                    break;

                case LedgerTxType.Split:
                    if (tx.SplitRatio > 0)
                    {
                        for (int i = 0; i < openLots.Count; i++)
                        {
                            var lot = openLots[i];
                            if (string.Equals(lot.Symbol, tx.Symbol, StringComparison.OrdinalIgnoreCase))
                            {
                                openLots[i] = lot with
                                {
                                    Quantity = lot.Quantity * tx.SplitRatio,
                                    CostPerUnitNative = lot.CostPerUnitNative / tx.SplitRatio
                                };
                            }
                        }
                    }
                    break;

                case LedgerTxType.Buy:
                    if (tx.Quantity <= 0) break;
                    double grossNative = (tx.Quantity * tx.Price) + tx.Fees + tx.Taxes;
                    AddCash(tx.Currency, -grossNative);
                    double costPerUnitNative = grossNative * minorFactor / tx.Quantity;
                    double costBasisBase = double.IsNaN(fx)
                        ? double.NaN
                        : ((tx.Quantity * tx.Price) + tx.Fees + tx.Taxes) * fx;

                    openLots.Add(new OpenTaxLot(
                        LotId: tx.Id,
                        Symbol: tx.Symbol.Trim().ToUpperInvariant(),
                        OpenDate: tx.TradeDate,
                        Quantity: tx.Quantity,
                        CostPerUnitNative: costPerUnitNative,
                        CostBasisBase: costBasisBase,
                        Currency: normCcy,
                        Sector: tx.Sector,
                        AssetClass: tx.AssetClass,
                        Country: tx.Country));
                    break;

                case LedgerTxType.Sell:
                    if (tx.Quantity <= 0) break;
                    double netProceedsNative = (tx.Quantity * tx.Price) - tx.Fees - tx.Taxes;
                    AddCash(tx.Currency, netProceedsNative);

                    var symLots = openLots
                        .Where(l => string.Equals(l.Symbol, tx.Symbol, StringComparison.OrdinalIgnoreCase) && l.Quantity > 1e-12)
                        .ToList();

                    if (symLots.Count == 0) break;

                    double? avgCostBasePerUnit = null;
                    if (method == TaxLotMethod.AverageCost)
                    {
                        double totalQty = symLots.Sum(l => l.Quantity);
                        double totalCost = symLots.Sum(l => l.CostBasisBase);
                        avgCostBasePerUnit = totalQty > 0 ? totalCost / totalQty : double.NaN;
                    }

                    IEnumerable<OpenTaxLot> orderedCandidates = method switch
                    {
                        TaxLotMethod.Lifo => symLots.OrderByDescending(l => l.OpenDate).ThenByDescending(l => openLots.IndexOf(l)),
                        TaxLotMethod.Hifo => symLots.OrderByDescending(l => l.CostPerUnitNative).ThenBy(l => l.OpenDate),
                        TaxLotMethod.SpecificLot => symLots
                            .OrderByDescending(l => !string.IsNullOrEmpty(tx.SpecificLotId) && string.Equals(l.LotId, tx.SpecificLotId, StringComparison.Ordinal))
                            .ThenBy(l => l.OpenDate),
                        _ => symLots.OrderBy(l => l.OpenDate).ThenBy(l => openLots.IndexOf(l)), // FIFO / AverageCost
                    };

                    double remaining = tx.Quantity;
                    foreach (var candidate in orderedCandidates)
                    {
                        if (remaining <= 1e-12) break;
                        int idx = openLots.FindIndex(l => l.LotId == candidate.LotId);
                        if (idx < 0) continue;

                        var lot = openLots[idx];
                        double take = Math.Min(remaining, lot.Quantity);
                        double fraction = take / lot.Quantity;

                        double lotCostPart = avgCostBasePerUnit.HasValue
                            ? (double.IsNaN(avgCostBasePerUnit.Value) ? double.NaN : take * avgCostBasePerUnit.Value)
                            : (double.IsNaN(lot.CostBasisBase) ? double.NaN : lot.CostBasisBase * fraction);

                        double sellFeeTaxPart = (tx.Fees + tx.Taxes) * (take / tx.Quantity);
                        double proceedsBase = double.IsNaN(fx)
                            ? double.NaN
                            : ((take * tx.Price) - sellFeeTaxPart) * fx;

                        double pnlBase = (double.IsNaN(proceedsBase) || double.IsNaN(lotCostPart))
                            ? double.NaN
                            : proceedsBase - lotCostPart;

                        int holdDays = Math.Max(0, tx.TradeDate.DayNumber - lot.OpenDate.DayNumber);

                        realized.Add(new RealizedGainRecord(
                            LotId: lot.LotId,
                            Symbol: lot.Symbol,
                            OpenDate: lot.OpenDate,
                            CloseDate: tx.TradeDate,
                            Quantity: take,
                            ProceedsBase: proceedsBase,
                            CostBasisBase: lotCostPart,
                            RealizedPnlBase: pnlBase,
                            HoldingDays: holdDays,
                            IsLongTerm: holdDays >= 365));

                        double leftQty = lot.Quantity - take;
                        if (leftQty <= 1e-12)
                        {
                            openLots.RemoveAt(idx);
                        }
                        else
                        {
                            double remBasis = double.IsNaN(lot.CostBasisBase)
                                ? double.NaN
                                : (avgCostBasePerUnit.HasValue
                                    ? lot.CostBasisBase - (take * avgCostBasePerUnit.Value)
                                    : lot.CostBasisBase * (1.0 - fraction));
                            openLots[idx] = lot with { Quantity = leftQty, CostBasisBase = remBasis };
                        }

                        remaining -= take;
                    }
                    break;
            }
        }

        return new LedgerReplayResult(openLots, realized, externalFlows, cashByCurrency);
    }

    public PortfolioValuationResult EvaluateValuation(
        IReadOnlyList<OpenTaxLot> openLots,
        IReadOnlyDictionary<string, double> marketPricesNative,
        IReadOnlyDictionary<string, double> fxRatesToBase,
        string baseCurrency = "USD")
    {
        var (normBase, _) = NormalizeMinorUnit(baseCurrency);
        var missingPrices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missingFx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var grouped = openLots
            .Where(l => l.Quantity > 1e-12)
            .GroupBy(l => (Symbol: l.Symbol.ToUpperInvariant(), Currency: l.Currency.ToUpperInvariant()));

        var lines = new List<ValuationLine>();
        double totalMkt = 0;
        double totalCost = 0;
        double totalUnrealized = 0;
        bool complete = true;

        foreach (var grp in grouped)
        {
            double qty = grp.Sum(l => l.Quantity);
            double costBasis = grp.Any(l => double.IsNaN(l.CostBasisBase)) ? double.NaN : grp.Sum(l => l.CostBasisBase);
            var sample = grp.First();

            var (normCcy, minorFactor) = NormalizeMinorUnit(grp.Key.Currency);
            bool hasPrice = marketPricesNative.TryGetValue(grp.Key.Symbol, out double px) && double.IsFinite(px) && px > 0;
            if (!hasPrice)
            {
                missingPrices.Add(grp.Key.Symbol);
                complete = false;
            }

            double? fx = null;
            bool hasFx;
            if (string.Equals(normCcy, normBase, StringComparison.OrdinalIgnoreCase))
            {
                fx = minorFactor;
                hasFx = true;
            }
            else if (fxRatesToBase.TryGetValue(normCcy, out double rate) && double.IsFinite(rate) && rate > 0)
            {
                fx = rate * minorFactor;
                hasFx = true;
            }
            else
            {
                hasFx = false;
                missingFx.Add(normCcy);
                complete = false;
            }

            double? mktValBase = (hasPrice && hasFx) ? qty * px * fx!.Value : null;
            double? unrealized = (mktValBase.HasValue && !double.IsNaN(costBasis))
                ? mktValBase.Value - costBasis
                : null;

            if (mktValBase.HasValue) totalMkt += mktValBase.Value;
            if (!double.IsNaN(costBasis)) totalCost += costBasis;
            else complete = false;
            if (unrealized.HasValue) totalUnrealized += unrealized.Value;

            lines.Add(new ValuationLine(
                grp.Key.Symbol,
                qty,
                hasPrice ? px : null,
                normCcy,
                fx,
                mktValBase,
                costBasis,
                unrealized,
                hasPrice,
                hasFx,
                sample.Sector,
                sample.AssetClass,
                sample.Country));
        }

        return new PortfolioValuationResult(
            normBase,
            totalMkt,
            totalCost,
            totalUnrealized,
            complete,
            missingPrices.OrderBy(x => x).ToList(),
            missingFx.OrderBy(x => x).ToList(),
            lines);
    }

    public ModifiedDietzResult ComputeModifiedDietz(SubPeriodInput period)
    {
        // Inflows (AmountBase > 0) weighted start-of-day (w = 1.0); outflows (AmountBase < 0) weighted end-of-day (w = 0.0)
        double inflows = period.Flows.Where(f => f.AmountBase > 0).Sum(f => f.AmountBase);
        double netFlows = period.Flows.Sum(f => f.AmountBase);
        double denom = period.StartValue + inflows;

        if (!double.IsFinite(denom) || denom <= 1e-9)
        {
            return new ModifiedDietzResult(0, IsValid: false, IsSuspect: false, Note: "Non-positive Modified Dietz denominator");
        }

        double ret = (period.EndValue - period.StartValue - netFlows) / denom;
        bool suspect = Math.Abs(ret) > 0.25;
        return new ModifiedDietzResult(ret, IsValid: true, IsSuspect: suspect, Note: suspect ? "|r| > 25% flagged suspect" : null);
    }

    public PerformanceSummary ComputePerformanceSummary(
        IReadOnlyList<SubPeriodInput> subPeriods,
        IReadOnlyList<ExternalCashFlow> cashFlowsIncludingTerminal,
        double riskFreeAnnual = 0.04)
    {
        if (subPeriods.Count == 0)
        {
            return new PerformanceSummary(0, null, ComputeXirr(cashFlowsIncludingTerminal), null, null, 0, false);
        }

        double cumFactor = 1.0;
        var validReturns = new List<double>();
        bool hasSuspect = false;

        foreach (var sp in subPeriods)
        {
            var r = ComputeModifiedDietz(sp);
            if (!r.IsValid) continue;
            if (r.IsSuspect) hasSuspect = true;
            cumFactor *= (1.0 + r.PeriodReturn);
            validReturns.Add(r.PeriodReturn);
        }

        double cumTwr = cumFactor - 1.0;
        int spanDays = Math.Max(0, subPeriods[^1].EndDate.DayNumber - subPeriods[0].StartDate.DayNumber);

        // GIPS rule: do NOT annualize returns < 365 days
        double? annTwr = spanDays >= 365 && cumFactor > 0
            ? Math.Pow(cumFactor, 365.25 / spanDays) - 1.0
            : null;

        // GIPS rule: minimum 20 observations for Volatility / Sharpe
        double? vol = null;
        double? sharpe = null;
        if (validReturns.Count >= 20)
        {
            double mean = validReturns.Average();
            double var = validReturns.Sum(r => (r - mean) * (r - mean)) / (validReturns.Count - 1);
            double avgPeriodDays = Math.Max(1.0, (double)spanDays / validReturns.Count);
            double periodsPerYear = 365.25 / avgPeriodDays;
            double annVol = Math.Sqrt(var) * Math.Sqrt(periodsPerYear);
            vol = annVol;

            double annMean = mean * periodsPerYear;
            if (annVol > 1e-10)
            {
                sharpe = (annMean - riskFreeAnnual) / annVol;
            }
        }

        return new PerformanceSummary(
            CumulativeTwr: cumTwr,
            AnnualizedTwr: annTwr,
            Xirr: ComputeXirr(cashFlowsIncludingTerminal),
            Volatility: vol,
            SharpeRatio: sharpe,
            ObservationCount: validReturns.Count,
            HasSuspectPeriods: hasSuspect);
    }

    public double? ComputeXirr(IReadOnlyList<ExternalCashFlow> flows)
    {
        if (flows.Count < 2) return null;
        if (flows.Any(f => !double.IsFinite(f.AmountBase))) return null;
        if (!flows.Any(f => f.AmountBase > 0) || !flows.Any(f => f.AmountBase < 0)) return null;

        var t0 = flows.Min(f => f.Date);
        double Npv(double rate)
        {
            double sum = 0;
            foreach (var f in flows)
            {
                double yrs = (f.Date.DayNumber - t0.DayNumber) / 365.25;
                sum += f.AmountBase / Math.Pow(1.0 + rate, yrs);
            }
            return sum;
        }

        double Dnpv(double rate)
        {
            double sum = 0;
            foreach (var f in flows)
            {
                double yrs = (f.Date.DayNumber - t0.DayNumber) / 365.25;
                if (yrs == 0) continue;
                sum -= yrs * f.AmountBase / Math.Pow(1.0 + rate, yrs + 1.0);
            }
            return sum;
        }

        double r = 0.10;
        for (int iter = 0; iter < 100; iter++)
        {
            double fVal = Npv(r);
            if (Math.Abs(fVal) < 1e-7) return r;
            double dVal = Dnpv(r);
            if (Math.Abs(dVal) < 1e-12) break;
            double next = r - (fVal / dVal);
            if (!double.IsFinite(next) || next <= -0.9999) next = (r - 0.99) * 0.5;
            if (Math.Abs(next - r) < 1e-9) return next;
            r = next;
        }

        return null;
    }

    public AllocationSummary ComputeAllocation(PortfolioValuationResult valuation)
    {
        var pricedLines = valuation.Lines.Where(l => l.MarketValueBase.HasValue && l.MarketValueBase.Value > 0).ToList();
        double total = pricedLines.Sum(l => l.MarketValueBase!.Value);
        if (total <= 0)
        {
            return new AllocationSummary(new Dictionary<string, List<AllocationBucket>>(), 0, 0, 0, 0, 0);
        }

        List<AllocationBucket> GroupBy(Func<ValuationLine, string> selector) =>
            pricedLines
                .GroupBy(l => string.IsNullOrWhiteSpace(selector(l)) ? "Unknown" : selector(l))
                .Select(g =>
                {
                    double val = g.Sum(x => x.MarketValueBase!.Value);
                    return new AllocationBucket(g.Key, val, (val / total) * 100.0);
                })
                .OrderByDescending(b => b.ValueBase)
                .ToList();

        var byDim = new Dictionary<string, List<AllocationBucket>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Sector"] = GroupBy(l => l.Sector ?? "Unclassified"),
            ["AssetClass"] = GroupBy(l => l.AssetClass ?? "Equity"),
            ["Country"] = GroupBy(l => l.Country ?? "Unknown"),
            ["Currency"] = GroupBy(l => l.Currency),
        };

        var posWeights = pricedLines
            .Select(l => l.MarketValueBase!.Value / total)
            .OrderByDescending(w => w)
            .ToList();

        double hhi = posWeights.Sum(w => w * w);
        double effN = hhi > 0 ? 1.0 / hhi : 0;
        double top1 = posWeights.Take(1).Sum() * 100.0;
        double top3 = posWeights.Take(3).Sum() * 100.0;
        double top5 = posWeights.Take(5).Sum() * 100.0;

        return new AllocationSummary(byDim, hhi, effN, top1, top3, top5);
    }
}
