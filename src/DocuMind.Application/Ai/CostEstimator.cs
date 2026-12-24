using DocuMind.Application.Common;
using Microsoft.Extensions.Options;

namespace DocuMind.Application.Ai;

public sealed class CostEstimator(IOptionsMonitor<PricingOptions> pricing)
{
    /// <summary>Returns null when no price is known, so the UI can say so instead of showing a misleading zero.</summary>
    /// <remarks>One token at $1 per million costs $0.000001, which is 1,000 nano-USD.</remarks>
    public long? EstimateNanoUsd(string model, long inputTokens, long outputTokens, double? inputPrice, double? outputPrice)
    {
        if (inputPrice is null || (outputPrice is null && outputTokens > 0))
        {
            if (!pricing.CurrentValue.Models.TryGetValue(model, out var known))
            {
                return null;
            }
            inputPrice ??= known.InputPerMillion;
            outputPrice ??= known.OutputPerMillion;
        }
        return (long)Math.Round((inputTokens * inputPrice.Value + outputTokens * (outputPrice ?? 0)) * 1000);
    }
}
