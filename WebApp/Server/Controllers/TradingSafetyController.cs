#nullable enable

using Microsoft.AspNetCore.Mvc;
using QuantResearchAgent.Services.Portfolio;
using QuantResearchAgent.Services.Trading;

namespace Server.Controllers;

[ApiController]
public sealed class TradingSafetyController : ControllerBase
{
    private readonly ActionCenterService _actionCenter;
    private readonly PortfolioLedgerEngine _ledger;

    public TradingSafetyController(ActionCenterService actionCenter, PortfolioLedgerEngine ledger)
    {
        _actionCenter = actionCenter;
        _ledger = ledger;
    }

    public sealed record ValidateOrderRequest(
        UnifiedOrderRequest Order,
        RiskLimitsConfig Limits,
        AccountRiskSnapshot Snapshot);

    [HttpPost("api/trading/safety/validate")]
    public ActionResult<RiskCheckResult> ValidateOrder([FromBody] ValidateOrderRequest request)
    {
        if (request?.Order == null || request.Limits == null || request.Snapshot == null)
        {
            return BadRequest(new { error = "Order, Limits, and Snapshot are required." });
        }

        return Ok(OrderValidator.CheckRisk(request.Order, request.Limits, request.Snapshot));
    }

    [HttpGet("api/trading/safety/pending")]
    public ActionResult<IReadOnlyList<PendingOrderRecord>> GetPending([FromQuery] bool includeResolved = false) =>
        Ok(_actionCenter.GetPendingOrders(includeResolved));

    public sealed record RejectOrderRequest(string? Reason = null);

    [HttpPost("api/trading/safety/reject/{id}")]
    public ActionResult<object> RejectOrder(string id, [FromBody] RejectOrderRequest? request = null)
    {
        bool ok = _actionCenter.RejectOrder(id, request?.Reason ?? "Rejected by operator");
        return ok ? Ok(new { rejected = true, id }) : NotFound(new { error = $"Pending order '{id}' not found or already resolved." });
    }

    [HttpGet("api/trading/safety/audit")]
    public ActionResult<IReadOnlyList<SafetyAuditEntry>> GetAudit([FromQuery] int limit = 100) =>
        Ok(_actionCenter.GetAuditLog(limit));

    public sealed record EvaluateLedgerRequest(
        List<LedgerTransaction> Transactions,
        Dictionary<string, double> MarketPricesNative,
        Dictionary<string, double> FxRatesToBase,
        string BaseCurrency = "USD",
        TaxLotMethod LotMethod = TaxLotMethod.Fifo);

    [HttpPost("api/portfolio/ledger/evaluate")]
    public ActionResult<object> EvaluateLedger([FromBody] EvaluateLedgerRequest request)
    {
        if (request?.Transactions == null)
        {
            return BadRequest(new { error = "Transactions list is required." });
        }

        var replay = _ledger.ReplayLedger(request.Transactions, request.BaseCurrency, request.LotMethod);
        var valuation = _ledger.EvaluateValuation(
            replay.OpenLots,
            request.MarketPricesNative ?? new(),
            request.FxRatesToBase ?? new(),
            request.BaseCurrency);
        var allocation = _ledger.ComputeAllocation(valuation);

        return Ok(new
        {
            replay,
            valuation,
            allocation,
        });
    }
}
