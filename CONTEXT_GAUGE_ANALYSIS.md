# Context Gauge Inflation/Contraction Analysis

## Problem Description
User reports that context use gauges are "rapidly inflating then contracting - far more than ever seen before."

## Analysis

### Context Tracking Mechanisms
The gateway has two context usage reporting mechanisms:

1. **ReportContextUsage**: Reports measured prompt-token count + context limit
   - Called after the real token count is measured
   - Used for the live "Context" gauge

2. **ReportServedContextUsage**: Reports what the model held after a local reply
   - Reports prompt + completion tokens from llama-server's usage
   - Shows the count the Client app's own gauge displays

### Token Density Ratio Calibration
The `_smoothedPromptTokenRatio` is calibrated on each turn:
- Updated with 0.7/0.3 smoothing factor (70% old, 30% new)
- Clamped between 0.5 and 3.0
- Used to convert between chars/4 estimate and measured tokens

### Potential Causes of Rapid Fluctuation

1. **Token Density Ratio Calibration**: The ratio is being updated on each turn, which could cause the gauge to fluctuate as it adjusts to the actual token density of the model.

2. **Different Measurement Sources**: The two reporting mechanisms might be showing different values:
   - `ReportContextUsage` uses measured prompt tokens
   - `ReportServedContextUsage` uses prompt + completion tokens

3. **Recent Changes**: The `stream_options.include_usage` injection might be affecting how usage is reported, though this shouldn't directly impact context tracking.

## Recent Changes Review

### Changes Made
1. Added `stream_options.include_usage` injection for local streaming requests
2. Updated terminal terminology from "turn" to "step"
3. Removed phantom zero bars from telemetry graph

### Impact on Context Tracking
- The `stream_options` change only affects the request payload, not context tracking
- The terminology changes are cosmetic and don't affect functionality
- The phantom zero bars fix only affects telemetry graph display

## Conclusion

The rapid inflation/contraction of context gauges is likely a pre-existing behavior related to the token density ratio calibration. The recent changes should not have directly caused this issue, but they may have made the behavior more noticeable.

## Recommendations

1. **Monitor the token density ratio**: Check if the ratio is stabilizing over time or continuing to fluctuate
2. **Compare measurement sources**: Verify that both context reporting mechanisms are showing consistent values
3. **Consider smoothing**: If the fluctuation is excessive, consider increasing the smoothing factor or adding additional stabilization

## Next Steps

1. Investigate the token density ratio calibration to see if it's stabilizing
2. Check if there are any logs or diagnostics that show the context gauge values over time
3. Consider adding additional logging to track context gauge changes
