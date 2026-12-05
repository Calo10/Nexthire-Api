using Nexa.Billing.Client;

namespace nexthire_api.Billing.Metering;

/// <summary>
/// Workflow executions: 1 unit per logical execution, keyed by the execution id. Boundary: the execution is persisted (started).
/// Retries, delay resumes, inbound resumes and step re-runs reuse the same execution id and never consume again; AI, email and
/// WhatsApp used inside the workflow are metered separately by their own meters (no double counting).
/// </summary>
public static class WorkflowExecutionMetering
{
    /// <returns>True when <paramref name="insert"/> created the execution; false when it already existed (duplicate trigger).</returns>
    public static async Task<bool> StartAsync(IConsumptionMeter meter, Guid orgId, Guid executionId, string source,
        Func<Task<bool>> insert, CancellationToken ct)
    {
        var ticket = await meter.ReserveAsync(orgId, MeterKinds.WorkflowExecution, NextHireBillingFeatures.AutomationExecutionsMonthly,
            $"workflow.execution.{source}", 1, executionId.ToString("N"), null, ct);
        bool created;
        try
        {
            created = await insert();
        }
        catch
        {
            if (!ticket.AlreadyProcessed) await meter.ReleaseAsync(ticket, "execution_not_created", CancellationToken.None);
            throw;
        }

        if (!created)
        {
            // Same logical execution already exists: it was (or will be) counted once under the same key.
            if (!ticket.AlreadyProcessed) await meter.ReleaseAsync(ticket, "duplicate_execution", CancellationToken.None);
            return false;
        }
        if (!ticket.AlreadyProcessed) await meter.ConfirmAsync(ticket, null, CancellationToken.None);
        return true;
    }
}
