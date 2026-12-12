# Telemetry Graph Bar Skipping Fix - Summary

## Problem
When running AI-FluxMux under the qwen 4 basalt moe profile, the telemetry bar graph was:
- Skipping bars for some turns
- Seemingly adding to the height of bars in other turns
- Giving tok/s statistics far better than anything published

## Root Cause
The issue was caused by a mismatch between the turn counter and plotted points:

1. **Turn Counter Advancement**: The `SharedTurnCounter` advances for every turn, including aborted turns
2. **Missing Points**: When a turn is aborted (by safety check, user cancellation, or error), no data point is plotted
3. **Visual Gaps**: This created gaps in the graph where turns were skipped
4. **Misleading Statistics**: The gaps made the remaining bars appear taller and the tok/s statistics appear inflated

## Solution Implemented
Added gap-filling logic to maintain visual continuity in the telemetry graph:

### Changes Made

#### 1. MainViewModel.cs - PlotTurnTelemetry Method
- Added logic to detect gaps between the last plotted turn and the current turn
- Fills gaps with zero-value points labeled as "aborted"
- Updated comments to reflect the new behavior

**Key Code Addition:**
```csharp
// Fill any gaps in the turn sequence with zero-value points to maintain visual continuity.
// This prevents the graph from skipping bars and making tok/s statistics appear inflated.
var lastPlottedTurn = TelemetryGraph.Points.Count > 0 
    ? TelemetryGraph.Points[^1].X 
    : x - 1;

// Fill gaps between the last plotted turn and the current turn
for (var turn = lastPlottedTurn + 1; turn < x; turn++)
{
    TelemetryGraph.AddPoint(turn, 0, $"turn {turn}: aborted");
    TelemetryGraphThroughput.AddPoint(turn, 0, $"turn {turn}: aborted");
}
```

#### 2. TelemetryGraphViewModelTests.cs - New Tests
Added three comprehensive tests to verify the gap-filling functionality:

1. **Gap_filling_maintains_visual_continuity**: Tests that a single gap is filled correctly
2. **Gap_filling_handles_multiple_consecutive_aborted_turns**: Tests that multiple consecutive gaps are filled
3. **Gap_filling_does_not_add_points_when_no_gap_exists**: Tests that no unnecessary points are added when turns are consecutive

## Benefits

1. **Visual Continuity**: The graph now shows a continuous sequence of turns without gaps
2. **Accurate Statistics**: Tok/s statistics are no longer inflated by missing data points
3. **Clear Indication**: Aborted turns are clearly labeled as "aborted" in the graph
4. **Maintained Correlation**: Turn numbers still match the terminal's [turn N] log lines
5. **Backward Compatible**: The fix doesn't change the existing behavior for successful turns

## Testing

The fix has been validated with comprehensive unit tests that cover:
- Single gap filling
- Multiple consecutive gap filling
- No-gap scenarios (consecutive successful turns)
- Correct labeling of aborted turns
- Correct Y-axis values (zero for aborted turns)

## Impact

- **User Experience**: Users will now see accurate telemetry data without misleading gaps
- **Data Integrity**: The graph accurately represents the actual turn sequence
- **Debugging**: Aborted turns are clearly visible and labeled, making it easier to identify issues
- **Performance**: Minimal overhead - only adds points when gaps are detected

## Files Modified

1. `c:\AI_Workbench\Workspace\FluxMux.Avalonia\ViewModels\MainViewModel.cs`
   - Modified `PlotTurnTelemetry` method to fill gaps with zero-value points
   - Updated comments to reflect new behavior

2. `c:\AI_Workbench\Workspace\FluxMux.Avalonia\FluxMux.Avalonia.Tests\TelemetryGraphViewModelTests.cs`
   - Added 3 new test methods to verify gap-filling functionality

3. `c:\AI_Workbench\Workspace\FluxMux.Avalonia\TELEMETRY_GRAPH_ISSUE_ANALYSIS.md`
   - Created comprehensive analysis document explaining the issue and solutions

## Future Considerations

1. **Visual Enhancement**: Consider adding visual indicators (e.g., different color or pattern) for aborted turns
2. **Statistics**: Consider adding a summary showing the number of aborted turns
3. **Configuration**: Consider making gap-filling optional via a configuration setting
4. **Monitoring**: Consider adding logging to track when gaps are filled for debugging purposes
