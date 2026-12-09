using System.Text.Json;
using QuantResearchAgent.Services;
using QuantResearchAgent.Services.Quant;

namespace Server.Services;

public sealed record OptionContractGreeks(
    string ContractSymbol,
    string Type,
    double Strike,
    double LastPrice,
    double Bid,
    double Ask,
    long Volume,
    long OpenInterest,
    double ImpliedVolatility,
    double Delta,
    double Gamma,
    double Theta,
    double Vega,
    double Rho,
    double GexMillions);

public sealed record StrikeAnalyticsRow(
    double Strike,
    long CallOi,
    long PutOi,
    long CallVolume,
    long PutVolume,
    double CallIv,
    double PutIv,
    double CallGexMillions,
    double PutGexMillions,
    double NetGexMillions);

public sealed class OptionsAnalyticsResult
{
    public string Symbol { get; set; } = string.Empty;
    public double SpotPrice { get; set; }
    public long SelectedExpiration { get; set; }
    public string SelectedExpirationDate { get; set; } = string.Empty;
    public int DaysToExpiration { get; set; }
    public List<long> Expirations { get; set; } = new();
    public double RiskFreeRate { get; set; } = 0.0425;
    public double MaxPainStrike { get; set; }
    public double CallWallStrike { get; set; }
    public double PutWallStrike { get; set; }
    public double ZeroGammaLevel { get; set; }
    public double TotalNetGexMillions { get; set; }
    public double TotalCallGexMillions { get; set; }
    public double TotalPutGexMillions { get; set; }
    public long TotalCallOi { get; set; }
    public long TotalPutOi { get; set; }
    public long TotalCallVolume { get; set; }
    public long TotalPutVolume { get; set; }
    public double PutCallOiRatio { get; set; }
    public double PutCallVolumeRatio { get; set; }
    public double AtmIvPct { get; set; }
    public double Skew25DeltaPct { get; set; }
    public string DataSource { get; set; } = "YAHOO";
    public List<StrikeAnalyticsRow> Strikes { get; set; } = new();
    public List<OptionContractGreeks> TopContracts { get; set; } = new();
}

public sealed class OptionsPayoffLeg
{
    public string Type { get; set; } = "call"; // call | put | stock
    public string Action { get; set; } = "buy"; // buy | sell
    public double Strike { get; set; }
    public double Premium { get; set; }
    public int Quantity { get; set; } = 1;
    public double ImpliedVolatility { get; set; } = 0.35;
}

public sealed class OptionsPayoffRequest
{
    public string Symbol { get; set; } = "NVDA";
    public double SpotPrice { get; set; }
    public int DaysToExpiration { get; set; } = 30;
    public double RiskFreeRate { get; set; } = 0.0425;
    public string? Preset { get; set; } // long_call | bull_call_spread | long_straddle | iron_condor | covered_call | protective_put
    public List<OptionsPayoffLeg>? Legs { get; set; }
}

public sealed class OptionsPayoffResult
{
    public string Symbol { get; set; } = string.Empty;
    public double SpotPrice { get; set; }
    public string StrategyName { get; set; } = string.Empty;
    public double NetDebitCredit { get; set; }
    public double MaxProfit { get; set; }
    public double MaxLoss { get; set; }
    public List<double> Breakevens { get; set; } = new();
    public double NetDelta { get; set; }
    public double NetGamma { get; set; }
    public double NetTheta { get; set; }
    public double NetVega { get; set; }
    public List<OptionsPayoffLeg> Legs { get; set; } = new();
    public List<PayoffPoint> Curve { get; set; } = new();
}

public sealed record PayoffPoint(double Price, double ExpiryPnl, double TodayPnl);

public sealed class QuantOptionsEngine
{
    private readonly YFinanceApiService _yahoo;
    private readonly ILogger<QuantOptionsEngine> _logger;
    private readonly TreasuryYieldCurveService? _curveService;

    public QuantOptionsEngine(
        YFinanceApiService yahoo,
        ILogger<QuantOptionsEngine> logger,
        TreasuryYieldCurveService? curveService = null)
    {
        _yahoo = yahoo;
        _logger = logger;
        _curveService = curveService;
    }

    public async Task<OptionsAnalyticsResult> AnalyzeChainAsync(string symbol, long? expiration = null, CancellationToken ct = default)
    {
        var sym = (symbol ?? "NVDA").Trim().ToUpperInvariant();
        string dataSource = "YAHOO";
        double spot = 0;
        List<long> expirations;
        long selExp;
        DateTime expDt;
        double dte;
        double r;
        List<OptionContractGreeks> calls;
        List<OptionContractGreeks> puts;

        var cboeChain = _curveService != null ? await _curveService.FetchCboeChainAsync(sym, expiration, ct) : null;
        if (cboeChain != null && (cboeChain.Calls.Count > 0 || cboeChain.Puts.Count > 0))
        {
            dataSource = "CBOE_DELAYED";
            spot = cboeChain.SpotPrice;
            expirations = cboeChain.Expirations;
            selExp = cboeChain.SelectedExpiration;
            expDt = DateTimeOffset.FromUnixTimeSeconds(selExp).UtcDateTime;
            dte = Math.Max(0.5, (expDt - DateTime.UtcNow).TotalDays);
            double tYears = dte / 365.0;
            r = await _curveService!.GetRiskFreeRateAsync(dte, ct);
            calls = MapCboeContracts(cboeChain.Calls, "call", spot, tYears, r);
            puts = MapCboeContracts(cboeChain.Puts, "put", spot, tYears, r);
        }
        else
        {
            using var doc = await _yahoo.FetchOptionsAsync(sym.Replace('.', '-'), expiration, ct);
            if (doc == null)
            {
                throw new InvalidOperationException($"Could not fetch live options chain for {sym}.");
            }

            var root = doc.RootElement.GetProperty("optionChain").GetProperty("result");
            if (root.GetArrayLength() == 0)
            {
                throw new InvalidOperationException($"No options chain returned for {sym}.");
            }

            var item = root[0];
            if (item.TryGetProperty("quote", out var quoteEl) && quoteEl.TryGetProperty("regularMarketPrice", out var priceEl) && priceEl.ValueKind == JsonValueKind.Number)
            {
                spot = priceEl.GetDouble();
            }

            expirations = new List<long>();
            if (item.TryGetProperty("expirationDates", out var expArr))
            {
                foreach (var e in expArr.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.Number) expirations.Add(e.GetInt64());
            }

            var optionsArr = item.GetProperty("options");
            if (optionsArr.GetArrayLength() == 0)
            {
                throw new InvalidOperationException($"Empty options expiry data for {sym}.");
            }

            var chain = optionsArr[0];
            selExp = chain.TryGetProperty("expirationDate", out var selEl) && selEl.ValueKind == JsonValueKind.Number
                ? selEl.GetInt64()
                : expirations.FirstOrDefault();

            expDt = DateTimeOffset.FromUnixTimeSeconds(selExp).UtcDateTime;
            dte = Math.Max(0.5, (expDt - DateTime.UtcNow).TotalDays);
            double tYears = dte / 365.0;
            r = _curveService != null ? await _curveService.GetRiskFreeRateAsync(dte, ct) : 0.0425;

            calls = ParseContracts(chain, "calls", "call", spot, tYears, r);
            puts = ParseContracts(chain, "puts", "put", spot, tYears, r);
        }

        if (spot <= 0)
        {
            var allStrikes = calls.Concat(puts).Select(c => c.Strike).OrderBy(s => s).ToList();
            if (allStrikes.Count > 0) spot = allStrikes[allStrikes.Count / 2];
        }

        // Group by strike
        var strikeMap = new SortedDictionary<double, StrikeAccumulator>();
        foreach (var c in calls)
        {
            if (!strikeMap.TryGetValue(c.Strike, out var acc)) { acc = new StrikeAccumulator(); strikeMap[c.Strike] = acc; }
            acc.CallOi += c.OpenInterest;
            acc.CallVol += c.Volume;
            acc.CallIv = c.ImpliedVolatility;
            acc.CallGex += c.GexMillions;
        }
        foreach (var p in puts)
        {
            if (!strikeMap.TryGetValue(p.Strike, out var acc)) { acc = new StrikeAccumulator(); strikeMap[p.Strike] = acc; }
            acc.PutOi += p.OpenInterest;
            acc.PutVol += p.Volume;
            acc.PutIv = p.ImpliedVolatility;
            acc.PutGex += p.GexMillions; // negative for dealer put gamma
        }

        var allRows = strikeMap.Select(kv => new StrikeAnalyticsRow(
            kv.Key,
            kv.Value.CallOi,
            kv.Value.PutOi,
            kv.Value.CallVol,
            kv.Value.PutVol,
            Math.Round(kv.Value.CallIv * 100, 2),
            Math.Round(kv.Value.PutIv * 100, 2),
            Math.Round(kv.Value.CallGex, 3),
            Math.Round(kv.Value.PutGex, 3),
            Math.Round(kv.Value.CallGex + kv.Value.PutGex, 3))).ToList();

        // Filter to near-the-money band (+/- 35% of spot) for crisp chart readability, keeping at least 15 strikes
        var nearRows = allRows.Where(row => spot <= 0 || (row.Strike >= spot * 0.65 && row.Strike <= spot * 1.35)).ToList();
        if (nearRows.Count < 10) nearRows = allRows;

        // Max Pain: strike S minimizing sum(max(0, S - K)*CallOI + max(0, K - S)*PutOI)
        double maxPain = spot;
        double minPayout = double.MaxValue;
        foreach (var cand in allRows)
        {
            double payout = 0;
            foreach (var row in allRows)
            {
                if (cand.Strike > row.Strike) payout += (cand.Strike - row.Strike) * row.CallOi;
                if (row.Strike > cand.Strike) payout += (row.Strike - cand.Strike) * row.PutOi;
            }
            if (payout < minPayout) { minPayout = payout; maxPain = cand.Strike; }
        }

        // Call wall, Put wall, Zero-Gamma flip level
        double callWall = nearRows.OrderByDescending(x => x.CallGexMillions).FirstOrDefault()?.Strike ?? spot;
        double putWall = nearRows.OrderBy(x => x.PutGexMillions).FirstOrDefault()?.Strike ?? spot;

        double zeroGamma = spot;
        double bestFlipDist = double.MaxValue;
        for (int i = 1; i < nearRows.Count; i++)
        {
            var prev = nearRows[i - 1];
            var curr = nearRows[i];
            if ((prev.NetGexMillions <= 0 && curr.NetGexMillions >= 0) || (prev.NetGexMillions >= 0 && curr.NetGexMillions <= 0))
            {
                double denom = Math.Abs(curr.NetGexMillions - prev.NetGexMillions);
                double frac = denom > 1e-9 ? Math.Abs(prev.NetGexMillions) / denom : 0.5;
                double interp = prev.Strike + (frac * (curr.Strike - prev.Strike));
                double dist = Math.Abs(interp - spot);
                if (dist < bestFlipDist) { bestFlipDist = dist; zeroGamma = interp; }
            }
        }

        // ATM IV and 25-Delta Put-Call Skew
        var atmCall = calls.OrderBy(c => Math.Abs(c.Strike - spot)).FirstOrDefault();
        var atmPut = puts.OrderBy(p => Math.Abs(p.Strike - spot)).FirstOrDefault();
        double atmIv = ((atmCall?.ImpliedVolatility ?? 0) + (atmPut?.ImpliedVolatility ?? 0)) / (atmCall != null && atmPut != null ? 2.0 : 1.0);
        var put25 = puts.Where(p => p.ImpliedVolatility > 0.01).OrderBy(p => Math.Abs(p.Delta + 0.25)).FirstOrDefault();
        var call25 = calls.Where(c => c.ImpliedVolatility > 0.01).OrderBy(c => Math.Abs(c.Delta - 0.25)).FirstOrDefault();
        double skew25 = (put25 != null && call25 != null) ? (put25.ImpliedVolatility - call25.ImpliedVolatility) * 100.0 : 0;

        long totalCallOi = calls.Sum(c => c.OpenInterest);
        long totalPutOi = puts.Sum(p => p.OpenInterest);
        long totalCallVol = calls.Sum(c => c.Volume);
        long totalPutVol = puts.Sum(p => p.Volume);
        double totalCallGex = calls.Sum(c => c.GexMillions);
        double totalPutGex = puts.Sum(p => p.GexMillions);

        var topContracts = calls.Concat(puts)
            .OrderByDescending(c => c.OpenInterest + c.Volume)
            .Take(20)
            .ToList();

        return new OptionsAnalyticsResult
        {
            Symbol = sym,
            SpotPrice = Math.Round(spot, 2),
            SelectedExpiration = selExp,
            SelectedExpirationDate = expDt.ToString("yyyy-MM-dd"),
            DaysToExpiration = (int)Math.Ceiling(dte),
            Expirations = expirations.Take(12).ToList(),
            RiskFreeRate = r,
            MaxPainStrike = Math.Round(maxPain, 2),
            CallWallStrike = Math.Round(callWall, 2),
            PutWallStrike = Math.Round(putWall, 2),
            ZeroGammaLevel = Math.Round(zeroGamma, 2),
            TotalCallGexMillions = Math.Round(totalCallGex, 3),
            TotalPutGexMillions = Math.Round(totalPutGex, 3),
            TotalNetGexMillions = Math.Round(totalCallGex + totalPutGex, 3),
            TotalCallOi = totalCallOi,
            TotalPutOi = totalPutOi,
            TotalCallVolume = totalCallVol,
            TotalPutVolume = totalPutVol,
            PutCallOiRatio = totalCallOi > 0 ? Math.Round((double)totalPutOi / totalCallOi, 2) : 0,
            PutCallVolumeRatio = totalCallVol > 0 ? Math.Round((double)totalPutVol / totalCallVol, 2) : 0,
            AtmIvPct = Math.Round(atmIv * 100.0, 2),
            Skew25DeltaPct = Math.Round(skew25, 2),
            DataSource = dataSource,
            Strikes = nearRows,
            TopContracts = topContracts,
        };
    }

    public OptionsPayoffResult ComputePayoff(OptionsPayoffRequest req)
    {
        double spot = req.SpotPrice > 0 ? req.SpotPrice : 100;
        double t = Math.Max(1, req.DaysToExpiration) / 365.0;
        double r = req.RiskFreeRate > 0 ? req.RiskFreeRate : 0.0425;
        var legs = req.Legs != null && req.Legs.Count > 0 ? req.Legs : BuildPresetLegs(req.Preset ?? "bull_call_spread", spot, t, r);
        string name = string.IsNullOrWhiteSpace(req.Preset) ? "Custom Multi-Leg Strategy" : req.Preset.Replace('_', ' ').ToUpperInvariant();

        // Ensure premiums are populated via Black-Scholes if omitted
        foreach (var leg in legs)
        {
            if (leg.Type != "stock" && leg.Premium <= 0)
            {
                double iv = leg.ImpliedVolatility > 0 ? leg.ImpliedVolatility : 0.35;
                leg.Premium = Math.Round(BlackScholesPrice(leg.Type == "call", spot, leg.Strike, t, r, iv), 2);
            }
        }

        double netDebitCredit = 0;
        double netDelta = 0, netGamma = 0, netTheta = 0, netVega = 0;
        foreach (var leg in legs)
        {
            int dir = leg.Action.Equals("sell", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
            int qty = Math.Max(1, leg.Quantity);
            if (leg.Type.Equals("stock", StringComparison.OrdinalIgnoreCase))
            {
                netDelta += dir * qty * 100;
            }
            else
            {
                bool isCall = leg.Type.Equals("call", StringComparison.OrdinalIgnoreCase);
                double iv = leg.ImpliedVolatility > 0 ? leg.ImpliedVolatility : 0.35;
                var g = BlackScholesGreeks(isCall, spot, leg.Strike, t, r, iv);
                netDebitCredit += -dir * leg.Premium * qty * 100.0;
                netDelta += dir * g.Delta * qty * 100.0;
                netGamma += dir * g.Gamma * qty * 100.0;
                netTheta += dir * g.Theta * qty * 100.0;
                netVega += dir * g.Vega * qty * 100.0;
            }
        }

        var curve = new List<PayoffPoint>();
        double lowP = Math.Max(1, spot * 0.7);
        double highP = spot * 1.3;
        int steps = 60;
        double maxProfit = double.MinValue;
        double maxLoss = double.MaxValue;
        var breakevens = new List<double>();
        double? prevPnl = null;
        double prevPrice = lowP;

        for (int i = 0; i <= steps; i++)
        {
            double px = lowP + ((highP - lowP) * i / steps);
            double expPnl = 0;
            double todayPnl = 0;
            foreach (var leg in legs)
            {
                int dir = leg.Action.Equals("sell", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
                int qty = Math.Max(1, leg.Quantity);
                if (leg.Type.Equals("stock", StringComparison.OrdinalIgnoreCase))
                {
                    double p = dir * (px - spot) * qty * 100.0;
                    expPnl += p;
                    todayPnl += p;
                }
                else
                {
                    bool isCall = leg.Type.Equals("call", StringComparison.OrdinalIgnoreCase);
                    double intrinsic = isCall ? Math.Max(0, px - leg.Strike) : Math.Max(0, leg.Strike - px);
                    expPnl += dir * (intrinsic - leg.Premium) * qty * 100.0;
                    double iv = leg.ImpliedVolatility > 0 ? leg.ImpliedVolatility : 0.35;
                    double theo = BlackScholesPrice(isCall, px, leg.Strike, t, r, iv);
                    todayPnl += dir * (theo - leg.Premium) * qty * 100.0;
                }
            }
            if (expPnl > maxProfit) maxProfit = expPnl;
            if (expPnl < maxLoss) maxLoss = expPnl;
            if (prevPnl.HasValue && ((prevPnl.Value < 0 && expPnl >= 0) || (prevPnl.Value > 0 && expPnl <= 0)))
            {
                double frac = Math.Abs(prevPnl.Value) / Math.Max(1e-9, Math.Abs(expPnl - prevPnl.Value));
                breakevens.Add(Math.Round(prevPrice + frac * (px - prevPrice), 2));
            }
            prevPnl = expPnl;
            prevPrice = px;
            curve.Add(new PayoffPoint(Math.Round(px, 2), Math.Round(expPnl, 2), Math.Round(todayPnl, 2)));
        }

        return new OptionsPayoffResult
        {
            Symbol = (req.Symbol ?? "NVDA").ToUpperInvariant(),
            SpotPrice = Math.Round(spot, 2),
            StrategyName = name,
            NetDebitCredit = Math.Round(netDebitCredit, 2),
            MaxProfit = Math.Round(maxProfit, 2),
            MaxLoss = Math.Round(maxLoss, 2),
            Breakevens = breakevens,
            NetDelta = Math.Round(netDelta, 2),
            NetGamma = Math.Round(netGamma, 4),
            NetTheta = Math.Round(netTheta, 2),
            NetVega = Math.Round(netVega, 2),
            Legs = legs,
            Curve = curve,
        };
    }

    private static List<OptionsPayoffLeg> BuildPresetLegs(string preset, double spot, double t, double r)
    {
        double RoundStrike(double x) => spot >= 50 ? Math.Round(x / 5.0) * 5.0 : Math.Round(x, 1);
        double atm = RoundStrike(spot);
        double step = Math.Max(1, RoundStrike(spot * 0.05));
        const double iv = 0.35;

        return preset.Trim().ToLowerInvariant() switch
        {
            "long_call" => new()
            {
                new OptionsPayoffLeg { Type = "call", Action = "buy", Strike = atm, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(true, spot, atm, t, r, iv), 2) },
            },
            "long_straddle" => new()
            {
                new OptionsPayoffLeg { Type = "call", Action = "buy", Strike = atm, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(true, spot, atm, t, r, iv), 2) },
                new OptionsPayoffLeg { Type = "put", Action = "buy", Strike = atm, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(false, spot, atm, t, r, iv), 2) },
            },
            "iron_condor" => new()
            {
                new OptionsPayoffLeg { Type = "put", Action = "buy", Strike = atm - 2 * step, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(false, spot, atm - 2 * step, t, r, iv), 2) },
                new OptionsPayoffLeg { Type = "put", Action = "sell", Strike = atm - step, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(false, spot, atm - step, t, r, iv), 2) },
                new OptionsPayoffLeg { Type = "call", Action = "sell", Strike = atm + step, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(true, spot, atm + step, t, r, iv), 2) },
                new OptionsPayoffLeg { Type = "call", Action = "buy", Strike = atm + 2 * step, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(true, spot, atm + 2 * step, t, r, iv), 2) },
            },
            "covered_call" => new()
            {
                new OptionsPayoffLeg { Type = "stock", Action = "buy", Strike = spot, Premium = spot },
                new OptionsPayoffLeg { Type = "call", Action = "sell", Strike = atm + step, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(true, spot, atm + step, t, r, iv), 2) },
            },
            _ => new() // bull_call_spread
            {
                new OptionsPayoffLeg { Type = "call", Action = "buy", Strike = atm, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(true, spot, atm, t, r, iv), 2) },
                new OptionsPayoffLeg { Type = "call", Action = "sell", Strike = atm + step, ImpliedVolatility = iv, Premium = Math.Round(BlackScholesPrice(true, spot, atm + step, t, r, iv), 2) },
            },
        };
    }

    private static List<OptionContractGreeks> MapCboeContracts(
        IReadOnlyList<CboeContractRow> rows, string type, double spot, double t, double r)
    {
        bool isCall = type == "call";
        var list = new List<OptionContractGreeks>(rows.Count);
        foreach (var c in rows)
        {
            double iv = c.ImpliedVolatility is > 0.001 and <= 5.0 ? c.ImpliedVolatility : 0.35;
            var g = spot > 0 ? BlackScholesGreeks(isCall, spot, c.Strike, t, r, iv) : default;
            double gamma = c.Gamma > 0 ? c.Gamma : g.Gamma;
            double delta = Math.Abs(c.Delta) > 0 ? c.Delta : g.Delta;
            double theta = Math.Abs(c.Theta) > 0 ? c.Theta : g.Theta;
            double vega = Math.Abs(c.Vega) > 0 ? c.Vega : g.Vega;
            double gexSign = isCall ? 1.0 : -1.0;
            double gexMillions = spot > 0 ? gexSign * gamma * c.OpenInterest * 100.0 * spot * spot * 0.01 / 1_000_000.0 : 0;

            list.Add(new OptionContractGreeks(
                c.ContractSymbol,
                type,
                c.Strike,
                Math.Round(c.LastPrice, 2),
                Math.Round(c.Bid, 2),
                Math.Round(c.Ask, 2),
                c.Volume,
                c.OpenInterest,
                Math.Round(iv, 4),
                Math.Round(delta, 4),
                Math.Round(gamma, 5),
                Math.Round(theta, 4),
                Math.Round(vega, 4),
                Math.Round(g.Rho, 4),
                Math.Round(gexMillions, 4)));
        }
        return list;
    }

    private static List<OptionContractGreeks> ParseContracts(JsonElement chain, string propName, string type, double spot, double t, double r)
    {
        var list = new List<OptionContractGreeks>();
        if (!chain.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;

        bool isCall = type == "call";
        foreach (var el in arr.EnumerateArray())
        {
            double strike = GetDouble(el, "strike");
            if (strike <= 0) continue;
            double last = GetDouble(el, "lastPrice");
            double bid = GetDouble(el, "bid");
            double ask = GetDouble(el, "ask");
            long vol = GetLong(el, "volume");
            long oi = GetLong(el, "openInterest");
            double iv = GetDouble(el, "impliedVolatility");
            if (iv <= 0.001 || iv > 5.0) iv = 0.35;

            var g = spot > 0 ? BlackScholesGreeks(isCall, spot, strike, t, r, iv) : default;
            // Dealer Gamma Exposure in $Millions per 1% spot move: Gamma * OI * 100 * Spot^2 * 0.01 / 1e6
            double gexSign = isCall ? 1.0 : -1.0;
            double gexMillions = spot > 0 ? gexSign * g.Gamma * oi * 100.0 * spot * spot * 0.01 / 1_000_000.0 : 0;

            list.Add(new OptionContractGreeks(
                el.TryGetProperty("contractSymbol", out var cs) ? cs.GetString() ?? "" : "",
                type,
                strike,
                Math.Round(last, 2),
                Math.Round(bid, 2),
                Math.Round(ask, 2),
                vol,
                oi,
                Math.Round(iv, 4),
                Math.Round(g.Delta, 4),
                Math.Round(g.Gamma, 5),
                Math.Round(g.Theta, 4),
                Math.Round(g.Vega, 4),
                Math.Round(g.Rho, 4),
                Math.Round(gexMillions, 4)));
        }
        return list;
    }

    private static double GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static long GetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private sealed class StrikeAccumulator
    {
        public long CallOi, PutOi, CallVol, PutVol;
        public double CallIv, PutIv, CallGex, PutGex;
    }

    public readonly record struct BsGreeks(double Delta, double Gamma, double Theta, double Vega, double Rho);

    public static double BlackScholesPrice(bool isCall, double s, double k, double t, double r, double sigma)
    {
        if (t <= 1e-6 || sigma <= 1e-6) return isCall ? Math.Max(0, s - k) : Math.Max(0, k - s);
        double sqrtT = Math.Sqrt(t);
        double d1 = (Math.Log(s / k) + (r + 0.5 * sigma * sigma) * t) / (sigma * sqrtT);
        double d2 = d1 - sigma * sqrtT;
        if (isCall)
            return s * NormCdf(d1) - k * Math.Exp(-r * t) * NormCdf(d2);
        return k * Math.Exp(-r * t) * NormCdf(-d2) - s * NormCdf(-d1);
    }

    public static BsGreeks BlackScholesGreeks(bool isCall, double s, double k, double t, double r, double sigma)
    {
        if (s <= 0 || k <= 0 || t <= 1e-6 || sigma <= 1e-6) return default;
        double sqrtT = Math.Sqrt(t);
        double d1 = (Math.Log(s / k) + (r + 0.5 * sigma * sigma) * t) / (sigma * sqrtT);
        double d2 = d1 - sigma * sqrtT;
        double pdf = NormPdf(d1);
        double delta = isCall ? NormCdf(d1) : NormCdf(d1) - 1.0;
        double gamma = pdf / (s * sigma * sqrtT);
        double vega = (s * pdf * sqrtT) / 100.0; // per 1% IV change
        double thetaAnnual = isCall
            ? (-(s * pdf * sigma) / (2 * sqrtT)) - (r * k * Math.Exp(-r * t) * NormCdf(d2))
            : (-(s * pdf * sigma) / (2 * sqrtT)) + (r * k * Math.Exp(-r * t) * NormCdf(-d2));
        double thetaDaily = thetaAnnual / 365.0;
        double rho = isCall
            ? (k * t * Math.Exp(-r * t) * NormCdf(d2)) / 100.0
            : (-k * t * Math.Exp(-r * t) * NormCdf(-d2)) / 100.0;
        return new BsGreeks(delta, gamma, thetaDaily, vega, rho);
    }

    private static double NormPdf(double x) => Math.Exp(-0.5 * x * x) / Math.Sqrt(2.0 * Math.PI);

    // Abramowitz & Stegun 7.1.26 approximation (max error < 1.5e-7)
    private static double NormCdf(double x)
    {
        double sign = x < 0 ? -1.0 : 1.0;
        double ax = Math.Abs(x) / Math.Sqrt(2.0);
        const double a1 = 0.254829592, a2 = -0.284496736, a3 = 1.421413741, a4 = -1.453152027, a5 = 1.061405429, p = 0.3275911;
        double t = 1.0 / (1.0 + p * ax);
        double y = 1.0 - (((((a5 * t + a4) * t) + a3) * t + a2) * t + a1) * t * Math.Exp(-ax * ax);
        return 0.5 * (1.0 + sign * y);
    }
}
