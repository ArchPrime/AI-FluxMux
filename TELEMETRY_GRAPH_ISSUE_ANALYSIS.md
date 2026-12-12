# Telemetry Graph Bar Skipping Issue - Analysis

## Problem Description
When running AI-FluxMux under the qwen 4 basalt moe profile, the telemetry bar graph:
- Skips the bar for some turns
- Seems to add to the height of bars in other turns
- Gives tok/s statistics far better than anything published

## Root Cause Analysis

### 1. Turn Counter vs. Plotted Points Mismatch

**Location**: `MainViewModel.cs` - `PlotTurnTelemetry()` method

The code uses `FluxMuxGatewayHost.SharedTurnCounter` as the X coordinate for each data point. However, when a turn is aborted (by safety check, user cancellation, or error), the SharedTurnCounter advances but no point is plotted. This creates gaps in the graph.

```csharp
var x = FluxMuxGatewayHost.SharedTurnCounter;
// If a turn is aborted, SharedTurnCounter advances but no point is plotted
```

### 2. Scroll Mode Positioning Issue

**Location**: `TelemetryGraphViewModel.cs` - `UpdateGraphStrings()` method (lines 1176-1201)

In scroll mode, bars are positioned based on turn indices:
```csharp
var newest = _maxX; // the most recent turn index
var slot = 100.0 / _scrollWindow;
nx = 100.0 - (newest - p.X + _scrollOffset) * slot + barWidthOffset;
```

When turns are skipped, the visual spacing becomes inconsistent because:
- The scroll window assumes contiguous turn indices
- Skipped turns create gaps that are not visually represented
- The bar positioning formula doesn't account for missing turns

### 3. Bar Value Label Positioning

**Location**: `TelemetryGraphViewModel.cs` - lines 1310-1350

In scroll mode, the code tries to find the 6 newest turns and position their labels. However, when turns are missing from the Points collection, the label positioning logic can fail to find matching screen positions, causing labels to be misplaced or hidden.

### 4. Y-Axis Scaling with Missing Data

**Location**: `TelemetryGraphViewModel.cs` - `GetEffectiveYAxisRange()` method

When data points are missing, the Y-axis range calculation may not properly account for the gaps, potentially causing bars to appear taller than they should be relative to the axis scale.

## Impact

1. **Visual Confusion**: Users see gaps in the graph without understanding why
2. **Misleading Statistics**: The tok/s values may appear higher because:
   - Missing turns are not represented
   - The Y-axis scaling doesn't account for gaps
   - Bar heights may be visually exaggerated
3. **Data Integrity**: The graph doesn't accurately represent the actual turn sequence

## Proposed Solutions

### Solution 1: Fill Gaps with Zero-Value Points
Add zero-value points for aborted turns to maintain visual continuity:

```csharp
// In PlotTurnTelemetry, before adding the real point:
var lastPlottedTurn = TelemetryGraph.Points.Count > 0 
    ? TelemetryGraph.Points[^1].X 
    : x - 1;

// Fill any gaps with zero-value points
for (var turn = lastPlottedTurn + 1; turn < x; turn++)
{
    TelemetryGraph.AddPoint(turn, 0, $"turn {turn}: aborted");
    TelemetryGraphThroughput.AddPoint(turn, 0, $"turn {turn}: aborted");
}
```

### Solution 2: Use Sequential Index Instead of Turn Counter
Use a sequential index for the X coordinate instead of the turn counter:

```csharp
// Instead of: var x = FluxMuxGatewayHost.SharedTurnCounter;
var x = TelemetryGraph.Points.Count + 1; // Sequential index
```

This would eliminate gaps but lose the correlation with terminal turn numbers.

### Solution 3: Visual Gap Indication
Add visual indicators (e.g., dashed lines or markers) to show where turns were aborted:

```csharp
// Add a failure point at the aborted turn position
TelemetryGraph.AddPoint(x, 0, $"turn {x}: aborted", isFailure: true);
```

### Solution 4: Adjust Scroll Mode to Handle Gaps
Modify the scroll mode positioning to account for missing turns:

```csharp
// In UpdateGraphStrings, adjust the positioning formula to handle gaps
// This would require tracking which turns have data and which don't
```

## Recommended Approach

**Solution 1 (Fill Gaps with Zero-Value Points)** is recommended because:
1. It maintains visual continuity in the graph
2. It preserves the correlation with terminal turn numbers
3. It clearly shows where turns were aborted
4. It doesn't require changes to the scroll mode positioning logic
5. Users can see the actual turn sequence and understand gaps

## Implementation Notes

1. The zero-value points should be visually distinct (e.g., different color or pattern)
2. The Y-axis should handle zero values gracefully
3. The bar value labels should indicate "aborted" or similar
4. The trim window logic should still work correctly with zero-value points

## Testing Recommendations

1. Test with aborted turns to verify gaps are filled
2. Test with consecutive successful turns to verify normal operation
3. Test scroll mode with mixed successful/aborted turns
4. Verify Y-axis scaling is correct with zero-value points
5. Verify bar value labels are positioned correctly
