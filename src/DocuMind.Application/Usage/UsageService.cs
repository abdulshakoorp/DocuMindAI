using DocuMind.Application.Abstractions;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Usage;

public sealed record UsageRow(AiOperation Operation, string Model, int Calls, int FailedCalls, long InputTokens, long OutputTokens, double CostUsd, int UnpricedCalls);

public sealed record UsageDay(DateOnly Date, long Tokens, double CostUsd);

public sealed record UsageReport(IReadOnlyList<UsageRow> Rows, IReadOnlyList<UsageDay> Days, bool HasEstimates)
{
    public double TotalCostUsd => Rows.Sum(r => r.CostUsd);
    public long TotalTokens => Rows.Sum(r => r.InputTokens + r.OutputTokens);
    public int TotalCalls => Rows.Sum(r => r.Calls);
    public int UnpricedCalls => Rows.Sum(r => r.UnpricedCalls);
}

public sealed class UsageService(IAppDbContextFactory contexts, TimeProvider time)
{
    public async Task<UsageReport> GetReportAsync(Guid ownerId, int days, CancellationToken ct = default)
    {
        var today = time.GetUtcNow().UtcDateTime.Date;
        var since = today.AddDays(1 - days);
        await using var db = await contexts.CreateAsync(ct);
        var logs = db.AIUsageLogs.AsNoTracking().Where(u => u.OwnerId == ownerId && u.CreatedAtUtc >= since);

        var rows = await logs.GroupBy(u => new { u.Operation, u.Model })
            .Select(g => new
            {
                g.Key.Operation,
                g.Key.Model,
                Calls = g.Count(),
                Failed = g.Sum(u => u.Succeeded ? 0 : 1),
                Input = g.Sum(u => u.InputTokens),
                Output = g.Sum(u => u.OutputTokens),
                Cost = g.Sum(u => u.CostNanoUsd ?? 0),
                Unpriced = g.Sum(u => u.CostNanoUsd == null && u.InputTokens + u.OutputTokens > 0 ? 1 : 0),
            }).ToListAsync(ct);
        var perDay = await logs.GroupBy(u => u.CreatedAtUtc.Date)
            .Select(g => new { Date = g.Key, Tokens = g.Sum(u => u.InputTokens + u.OutputTokens), Cost = g.Sum(u => u.CostNanoUsd ?? 0) }).ToListAsync(ct);
        var hasEstimates = await logs.AnyAsync(u => u.IsEstimated && u.Succeeded, ct);

        return new UsageReport(
            rows.OrderByDescending(r => r.Cost).ThenByDescending(r => r.Input + r.Output)
                .Select(r => new UsageRow(r.Operation, r.Model, r.Calls, r.Failed, r.Input, r.Output, r.Cost / 1e9, r.Unpriced)).ToList(),
            Enumerable.Range(0, days).Select(i => since.AddDays(i)).Select(date =>
            {
                var day = perDay.FirstOrDefault(d => d.Date == date);
                return new UsageDay(DateOnly.FromDateTime(date), day?.Tokens ?? 0, (day?.Cost ?? 0) / 1e9);
            }).ToList(),
            hasEstimates);
    }
}
