#nullable enable

using QuantResearchAgent.Services.Portfolio;

namespace QuantResearchAgent.Services.Trading;

/// <summary>
/// Pure, zero-I/O pre-trade risk gate and approval router modeled on Fincept's
/// OrderValidator.h + OrderRiskGate.cpp + OrderApprovalRule.h.
/// </summary>
public static class OrderValidator
{
    public static bool IsPositionReducing(UnifiedOrderRequest order, AccountRiskSnapshot snapshot)
    {
        var existing = snapshot.OpenPositions.FirstOrDefault(p =>
            string.Equals(p.Symbol, order.Symbol, StringComparison.OrdinalIgnoreCase));
        if (existing == null || Math.Abs(existing.SignedQuantity) <= 1e-12) return false;

        if (existing.SignedQuantity > 0 && order.Side == OrderSide.Sell)
            return order.Quantity <= existing.SignedQuantity + 1e-9;

        if (existing.SignedQuantity < 0 && order.Side == OrderSide.Buy)
            return order.Quantity <= Math.Abs(existing.SignedQuantity) + 1e-9;

        return false;
    }

    public static bool TryConvertToCurrency(
        double amount,
        string rawSourceCurrency,
        string targetLimitsCurrency,
        IReadOnlyDictionary<string, double> fxRatesToLimits,
        out double converted)
    {
        converted = 0;
        if (!double.IsFinite(amount)) return false;

        var (normSrc, minorFactor) = PortfolioLedgerEngine.NormalizeMinorUnit(rawSourceCurrency);
        var (normTarget, targetMinor) = PortfolioLedgerEngine.NormalizeMinorUnit(targetLimitsCurrency);

        if (string.Equals(normSrc, normTarget, StringComparison.OrdinalIgnoreCase))
        {
            converted = amount * (minorFactor / targetMinor);
            return double.IsFinite(converted);
        }

        if (!fxRatesToLimits.TryGetValue(normSrc, out double rate) || !double.IsFinite(rate) || rate <= 0)
        {
            return false;
        }

        converted = amount * minorFactor * rate;
        return double.IsFinite(converted);
    }

    public static RiskCheckResult CheckRisk(
        UnifiedOrderRequest order,
        RiskLimitsConfig limits,
        AccountRiskSnapshot snapshot)
    {
        if (!snapshot.SettingsReadable)
        {
            return new RiskCheckResult(false, false, "SETTINGS_UNREADABLE",
                "Risk settings are unreadable; failing closed.", 0, 0);
        }

        if (!double.IsFinite(order.Quantity) || order.Quantity <= 0 ||
            !double.IsFinite(order.Price) || order.Price <= 0)
        {
            return new RiskCheckResult(false, false, "INVALID_NUMERIC",
                "Order quantity and price must be positive finite numbers.", 0, 0);
        }

        string limitsCcy = string.IsNullOrWhiteSpace(limits.LimitsCurrency)
            ? snapshot.LimitsCurrency
            : limits.LimitsCurrency;

        double rawNotional = order.Quantity * order.Price;
        if (!TryConvertToCurrency(rawNotional, order.PriceCurrency, limitsCcy, snapshot.FxRatesToLimitsCurrency, out double convertedNotional))
        {
            return new RiskCheckResult(false, false, "MISSING_FX_RATE",
                $"Missing valid FX conversion from '{order.PriceCurrency}' to '{limitsCcy}'.", 0, 0);
        }

        double totalDayPnl = 0;
        foreach (var kv in snapshot.DayPnlByCurrency)
        {
            if (!double.IsFinite(kv.Value))
            {
                return new RiskCheckResult(false, false, "INVALID_PNL",
                    $"Non-finite day P&L in currency '{kv.Key}'.", convertedNotional, 0);
            }
            if (!TryConvertToCurrency(kv.Value, kv.Key, limitsCcy, snapshot.FxRatesToLimitsCurrency, out double pnlConv))
            {
                return new RiskCheckResult(false, false, "MISSING_FX_RATE",
                    $"Missing FX rate for day P&L currency '{kv.Key}' to '{limitsCcy}'.", convertedNotional, 0);
            }
            totalDayPnl += pnlConv;
        }

        bool isReducing = IsPositionReducing(order, snapshot);

        // Absurd-order sanity guard (always active)
        if (order.Quantity > limits.MaxOrderQty)
        {
            return new RiskCheckResult(false, isReducing, "ABSURD_QTY",
                $"Order qty {order.Quantity} exceeds hard sanity cap {limits.MaxOrderQty}.",
                convertedNotional, totalDayPnl);
        }

        if (!order.IsDerivative && !isReducing &&
            limits.MaxNotionalMultipleOfBuyingPower > 0 &&
            convertedNotional > limits.MaxNotionalMultipleOfBuyingPower * Math.Max(0, snapshot.BuyingPower))
        {
            return new RiskCheckResult(false, isReducing, "ABSURD_NOTIONAL",
                $"Order notional {convertedNotional:F2} exceeds {limits.MaxNotionalMultipleOfBuyingPower}x buying power.",
                convertedNotional, totalDayPnl);
        }

        // Verified position-reducing orders bypass entry caps
        if (isReducing)
        {
            return new RiskCheckResult(true, true, null, null, convertedNotional, totalDayPnl);
        }

        if (limits.MaxDailyLoss > 0 && totalDayPnl <= -Math.Abs(limits.MaxDailyLoss))
        {
            return new RiskCheckResult(false, false, "MAX_DAILY_LOSS",
                $"Daily loss {totalDayPnl:F2} breached limit -{Math.Abs(limits.MaxDailyLoss):F2} {limitsCcy}.",
                convertedNotional, totalDayPnl);
        }

        if (limits.MaxOrderNotional > 0 && convertedNotional > limits.MaxOrderNotional)
        {
            return new RiskCheckResult(false, false, "MAX_ORDER_NOTIONAL",
                $"Order notional {convertedNotional:F2} exceeds MaxOrderNotional {limits.MaxOrderNotional:F2} {limitsCcy}.",
                convertedNotional, totalDayPnl);
        }

        var existingPos = snapshot.OpenPositions.FirstOrDefault(p =>
            string.Equals(p.Symbol, order.Symbol, StringComparison.OrdinalIgnoreCase));

        double existingNotional = 0;
        if (existingPos != null)
        {
            double posRaw = Math.Abs(existingPos.SignedQuantity) * existingPos.MarketPrice;
            if (!TryConvertToCurrency(posRaw, existingPos.Currency, limitsCcy, snapshot.FxRatesToLimitsCurrency, out existingNotional))
            {
                return new RiskCheckResult(false, false, "MISSING_FX_RATE",
                    $"Missing FX rate for existing position currency '{existingPos.Currency}'.",
                    convertedNotional, totalDayPnl);
            }
        }

        if (limits.MaxPositionNotional > 0 && (existingNotional + convertedNotional) > limits.MaxPositionNotional)
        {
            return new RiskCheckResult(false, false, "MAX_POSITION_NOTIONAL",
                $"Resulting position notional {(existingNotional + convertedNotional):F2} exceeds {limits.MaxPositionNotional:F2} {limitsCcy}.",
                convertedNotional, totalDayPnl);
        }

        if (limits.MaxOpenPositions > 0 && existingPos == null && snapshot.OpenPositions.Count >= limits.MaxOpenPositions)
        {
            return new RiskCheckResult(false, false, "MAX_OPEN_POSITIONS",
                $"Open position count {snapshot.OpenPositions.Count} reached max {limits.MaxOpenPositions}.",
                convertedNotional, totalDayPnl);
        }

        return new RiskCheckResult(true, false, null, null, convertedNotional, totalDayPnl);
    }

    public static bool IsWithinTradingWindow(TimeOnly localTime, TimeOnly start, TimeOnly end)
    {
        if (start <= end)
            return localTime >= start && localTime <= end;

        // Midnight-wrapping session (e.g., 22:00 -> 02:00)
        return localTime >= start || localTime <= end;
    }

    public static OrderApprovalDecision DecideApproval(
        UnifiedOrderRequest order,
        ExecutionMode? accountMode,
        bool accountKnown,
        ReduceOnlyStatus reduceOnly,
        bool cameFromApproval,
        bool isAgentContext)
    {
        // Prevent agent context from spoofing manual UI ticket source
        var effectiveSource = (isAgentContext && order.Source == OrderSource.Ticket)
            ? OrderSource.Agent
            : order.Source;

        if (cameFromApproval)
        {
            return new OrderApprovalDecision(ApprovalDecisionKind.Place, effectiveSource);
        }

        if (!accountKnown)
        {
            return new OrderApprovalDecision(ApprovalDecisionKind.Refuse, effectiveSource, "UNKNOWN_ACCOUNT");
        }

        // Verified reduce-only exits bypass Semi-Auto HITL so protective stops never stall
        if (effectiveSource is OrderSource.WorkflowExit or OrderSource.AlgoExit &&
            reduceOnly == ReduceOnlyStatus.Yes)
        {
            return new OrderApprovalDecision(ApprovalDecisionKind.Place, effectiveSource);
        }

        // Unreadable mode fails closed to SemiAuto
        var effectiveMode = accountMode ?? ExecutionMode.SemiAuto;
        if (effectiveMode == ExecutionMode.Auto)
        {
            return new OrderApprovalDecision(ApprovalDecisionKind.Place, effectiveSource);
        }

        if (effectiveSource == OrderSource.Ticket)
        {
            return new OrderApprovalDecision(ApprovalDecisionKind.Place, effectiveSource);
        }

        return new OrderApprovalDecision(ApprovalDecisionKind.Queue, effectiveSource,
            $"Source '{effectiveSource}' requires human approval in SemiAuto mode.");
    }
}
