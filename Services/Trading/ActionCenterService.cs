#nullable enable

using Microsoft.Extensions.Logging;

namespace QuantResearchAgent.Services.Trading;

/// <summary>
/// Semi-auto Human-In-The-Loop order approval queue, fail-closed pre-trade risk gate,
/// TTL expiry sweeper, and live-only Kill Switch modeled on Fincept's ActionCenter.h.
/// </summary>
public sealed class ActionCenterService
{
    private readonly object _sync = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _defaultTtl;
    private readonly ILogger<ActionCenterService>? _logger;

    private readonly Dictionary<string, ExecutionMode?> _accountModes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RiskLimitsConfig> _accountLimits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingOrderRecord> _pending = new(StringComparer.Ordinal);
    private readonly List<SafetyAuditEntry> _auditLog = new();

    public ActionCenterService(
        TimeProvider? timeProvider = null,
        int defaultTtlMinutes = 5,
        ILogger<ActionCenterService>? logger = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _defaultTtl = TimeSpan.FromMinutes(Math.Clamp(defaultTtlMinutes, 1, 240));
        _logger = logger;
    }

    public void RegisterAccount(string accountId, ExecutionMode? mode = ExecutionMode.SemiAuto, RiskLimitsConfig? limits = null)
    {
        lock (_sync)
        {
            _accountModes[accountId] = mode;
            if (limits != null) _accountLimits[accountId] = limits;
        }
    }

    public void SetAccountMode(string accountId, ExecutionMode? mode)
    {
        lock (_sync)
        {
            _accountModes[accountId] = mode;
        }
    }

    public void SetAccountLimits(string accountId, RiskLimitsConfig limits)
    {
        lock (_sync)
        {
            _accountLimits[accountId] = limits;
        }
    }

    public async Task<OrderSubmitResult> SubmitOrderAsync(
        UnifiedOrderRequest order,
        AccountRiskSnapshot snapshot,
        Func<UnifiedOrderRequest, CancellationToken, Task<string>> executeBrokerOrder,
        bool isAgentContext = false,
        CancellationToken ct = default)
    {
        RiskLimitsConfig limits;
        ExecutionMode? mode;
        bool accountKnown;

        lock (_sync)
        {
            accountKnown = _accountModes.TryGetValue(order.AccountId, out mode);
            limits = _accountLimits.TryGetValue(order.AccountId, out var l)
                ? l
                : new RiskLimitsConfig(LimitsCurrency: snapshot.LimitsCurrency);
        }

        var risk = OrderValidator.CheckRisk(order, limits, snapshot);
        if (!risk.Allowed)
        {
            RecordAudit(order.AccountId, "RISK_REFUSED", order.Symbol, risk.RefusalCode, risk.Reason ?? "Risk check failed");
            return new OrderSubmitResult(false, ApprovalDecisionKind.Refuse, RefusalCode: risk.RefusalCode, Message: risk.Reason);
        }

        var reduceOnly = risk.IsPositionReducing ? ReduceOnlyStatus.Yes : ReduceOnlyStatus.No;
        var decision = OrderValidator.DecideApproval(
            order,
            mode,
            accountKnown,
            reduceOnly,
            cameFromApproval: false,
            isAgentContext: isAgentContext);

        if (decision.Kind == ApprovalDecisionKind.Refuse)
        {
            RecordAudit(order.AccountId, "APPROVAL_REFUSED", order.Symbol, decision.Reason, "Account unknown or invalid");
            return new OrderSubmitResult(false, ApprovalDecisionKind.Refuse, RefusalCode: decision.Reason, Message: decision.Reason);
        }

        if (decision.Kind == ApprovalDecisionKind.Queue)
        {
            var now = _time.GetUtcNow();
            var rec = new PendingOrderRecord
            {
                Id = $"ord_{Guid.NewGuid():N}"[..16],
                Order = order,
                ReduceOnly = reduceOnly,
                CreatedAtUtc = now,
                ExpiresAtUtc = now.Add(_defaultTtl),
                Status = PendingOrderStatus.Pending,
            };

            lock (_sync)
            {
                _pending[rec.Id] = rec;
            }

            RecordAudit(order.AccountId, "QUEUED", order.Symbol, "SEMI_AUTO",
                $"Queued {rec.Id} from {decision.EffectiveSource}, expires at {rec.ExpiresAtUtc:O}");
            return new OrderSubmitResult(true, ApprovalDecisionKind.Queue, PendingId: rec.Id, Message: "Order queued for approval");
        }

        string brokerId = await executeBrokerOrder(order, ct);
        RecordAudit(order.AccountId, "PLACED", order.Symbol, null, $"Executed {decision.EffectiveSource} order -> {brokerId}");
        return new OrderSubmitResult(true, ApprovalDecisionKind.Place, BrokerOrderId: brokerId);
    }

    public int SweepExpired()
    {
        var now = _time.GetUtcNow();
        int count = 0;
        var expiredIds = new List<(string AccountId, string Symbol, string Id)>();

        lock (_sync)
        {
            foreach (var rec in _pending.Values)
            {
                if (rec.Status == PendingOrderStatus.Pending && now >= rec.ExpiresAtUtc)
                {
                    rec.Status = PendingOrderStatus.Expired;
                    rec.ResolutionNote = "TTL expired (fail-closed)";
                    count++;
                    expiredIds.Add((rec.Order.AccountId, rec.Order.Symbol, rec.Id));
                }
            }
        }

        foreach (var item in expiredIds)
        {
            RecordAudit(item.AccountId, "EXPIRED", item.Symbol, "TTL_EXPIRED", $"Pending order {item.Id} auto-expired");
        }

        return count;
    }

    public async Task<OrderSubmitResult> ApproveOrderAsync(
        string pendingId,
        Func<UnifiedOrderRequest, CancellationToken, Task<string>> executeBrokerOrder,
        CancellationToken ct = default)
    {
        PendingOrderRecord? rec;
        var now = _time.GetUtcNow();

        lock (_sync)
        {
            if (!_pending.TryGetValue(pendingId, out rec))
            {
                return new OrderSubmitResult(false, ApprovalDecisionKind.Refuse, RefusalCode: "NOT_FOUND", Message: "Pending order not found.");
            }

            if (rec.Status != PendingOrderStatus.Pending)
            {
                return new OrderSubmitResult(false, ApprovalDecisionKind.Refuse, RefusalCode: "INVALID_STATE",
                    Message: $"Order is already {rec.Status}.");
            }

            // Double-check TTL fail-closed inside approve
            if (now >= rec.ExpiresAtUtc)
            {
                rec.Status = PendingOrderStatus.Expired;
                rec.ResolutionNote = "Expired at approval check";
                RecordAudit(rec.Order.AccountId, "APPROVE_EXPIRED", rec.Order.Symbol, "TTL_EXPIRED",
                    $"Refused stale order {pendingId}");
                return new OrderSubmitResult(false, ApprovalDecisionKind.Refuse, RefusalCode: "TTL_EXPIRED",
                    Message: "Pending order TTL expired; approval refused.");
            }

            rec.Status = PendingOrderStatus.Approved;
            rec.ResolutionNote = "Approved by operator";
        }

        string brokerId = await executeBrokerOrder(rec.Order, ct);
        RecordAudit(rec.Order.AccountId, "APPROVED_PLACED", rec.Order.Symbol, null, $"Approved {pendingId} -> {brokerId}");
        return new OrderSubmitResult(true, ApprovalDecisionKind.Place, BrokerOrderId: brokerId, PendingId: pendingId);
    }

    public bool RejectOrder(string pendingId, string reason = "Rejected by operator")
    {
        PendingOrderRecord? rec;
        lock (_sync)
        {
            if (!_pending.TryGetValue(pendingId, out rec) || rec.Status != PendingOrderStatus.Pending)
                return false;

            rec.Status = PendingOrderStatus.Rejected;
            rec.ResolutionNote = reason;
        }

        RecordAudit(rec.Order.AccountId, "REJECTED", rec.Order.Symbol, "OPERATOR_REJECT", $"{pendingId}: {reason}");
        return true;
    }

    public async Task<KillSwitchAccountResult> RunKillSwitchAsync(
        string accountId,
        bool isLiveAccount,
        Func<CancellationToken, Task<int>> cancelOpenBrokerOrders,
        Func<CancellationToken, Task<int>> closeOpenPositions,
        CancellationToken ct = default)
    {
        if (!isLiveAccount)
        {
            RecordAudit(accountId, "KILL_SWITCH_SKIPPED", null, "PAPER_ACCOUNT", "Paper account skipped by live kill switch");
            return new KillSwitchAccountResult(accountId, Executed: false, Skipped: true, 0, 0, 0,
                "Paper account skipped by live kill switch.");
        }

        int rejectedPending = 0;
        lock (_sync)
        {
            foreach (var rec in _pending.Values)
            {
                if (rec.Status == PendingOrderStatus.Pending &&
                    string.Equals(rec.Order.AccountId, accountId, StringComparison.Ordinal))
                {
                    rec.Status = PendingOrderStatus.CancelledByKillSwitch;
                    rec.ResolutionNote = "Cancelled by Kill Switch";
                    rejectedPending++;
                }
            }
        }

        int cancelledOpen = await cancelOpenBrokerOrders(ct);
        int closedPositions = await closeOpenPositions(ct);

        RecordAudit(accountId, "KILL_SWITCH_EXECUTED", null, null,
            $"PendingCancelled={rejectedPending}, OpenOrdersCancelled={cancelledOpen}, PositionsClosed={closedPositions}");

        return new KillSwitchAccountResult(
            accountId,
            Executed: true,
            Skipped: false,
            PendingRejectedCount: rejectedPending,
            OpenOrdersCancelledCount: cancelledOpen,
            PositionsClosedCount: closedPositions);
    }

    public IReadOnlyList<PendingOrderRecord> GetPendingOrders(bool includeResolved = false)
    {
        SweepExpired();
        lock (_sync)
        {
            return _pending.Values
                .Where(p => includeResolved || p.Status == PendingOrderStatus.Pending)
                .OrderByDescending(p => p.CreatedAtUtc)
                .ToList();
        }
    }

    public IReadOnlyList<SafetyAuditEntry> GetAuditLog(int limit = 100)
    {
        lock (_sync)
        {
            return _auditLog.TakeLast(Math.Clamp(limit, 1, 1000)).Reverse().ToList();
        }
    }

    private void RecordAudit(string accountId, string action, string? symbol, string? code, string detail)
    {
        lock (_sync)
        {
            _auditLog.Add(new SafetyAuditEntry(_time.GetUtcNow(), accountId, action, symbol, code, detail));
            if (_auditLog.Count > 2000)
            {
                _auditLog.RemoveRange(0, _auditLog.Count - 2000);
            }
        }
        _logger?.LogInformation("[SafetyAudit] {Account} {Action} {Symbol} ({Code}): {Detail}",
            accountId, action, symbol ?? "-", code ?? "-", detail);
    }
}
