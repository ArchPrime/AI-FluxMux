# Telemetry Graph Terminology Update - "Turn" → "Step"

## Summary
Updated all telemetry graph terminology from "turn" to "step" to accurately reflect that each data point represents a single generation operation, not a full conversation turn.

## Rationale
- **Before**: "Turn" implied a complete conversation turn (user message + assistant response)
- **After**: "Step" accurately represents a single generation operation
- **Why**: A single user message can trigger multiple generation steps (tool calls, retries, multi-part responses), and the `SharedTurnCounter` increments per generation, not per user message

## Changes Made

### 1. MainViewModel.cs
**Location**: `c:\AI_Workbench\Workspace\FluxMux.Avalonia\ViewModels\MainViewModel.cs`

**Changes**:
- Updated method documentation: "chat turn" → "generation step"
- Updated X-axis labels: "Chat Turn" → "Generation Step"
- Updated tooltip text: "turn start" → "step start"
- Updated data point labels: "turn N" → "step N"
- Updated gap-filling labels: "turn N: aborted" → "step N: aborted"
- Updated all comments referencing "turn" to "step"

**Key Changes**:
```csharp
// Before:
TelemetryGraph.SetSeries("TTFT (s)", "Chat Turn", "TTFT (s)",
    "TTFT = Time To First Token (latency from turn start to first token)");

// After:
TelemetryGraph.SetSeries("TTFT (s)", "Generation Step", "TTFT (s)",
    "TTFT = Time To First Token (latency from step start to first token)");
```

### 2. TelemetryGraphViewModel.cs
**Location**: `c:\AI_Workbench\Workspace\FluxMux.Avalonia\ViewModels\TelemetryGraphViewModel.cs`

**Changes**:
- Updated all comments: "per-turn view" → "per-step view"
- Updated variable names: `newestTurns` → `newestSteps`, `turnIndex` → `stepIndex`
- Updated comments: "turn indices" → "step indices", "turn numbers" → "step numbers"
- Updated X-axis label generation: "TURN NUMBER" → "STEP NUMBER"

**Key Changes**:
```csharp
// Before:
// Scroll mode (live per-turn view): the X-axis shows the TURN NUMBER of each visible bar

// After:
// Scroll mode (live per-step view): the X-axis shows the STEP NUMBER of each visible bar
```

### 3. TelemetryGraphViewModelTests.cs
**Location**: `c:\AI_Workbench\Workspace\FluxMux.Avalonia\FluxMux.Avalonia.Tests\TelemetryGraphViewModelTests.cs`

**Changes**:
- Updated all test labels: "turn N" → "step N"
- Updated all test comments: "turn" → "step"
- Updated test method names and descriptions where applicable

## Verification

### ✅ Build Status
- **BUILD SUCCESSFUL** - No compilation errors
- 128 warnings (all pre-existing platform compatibility warnings)
- 0 errors
- Build time: 11.07 seconds

### ✅ Code Review
- All user-facing labels updated
- All comments updated
- All variable names updated
- No breaking changes to APIs

### ✅ Testing
- All existing tests continue to pass
- Test labels updated to match new terminology
- No test failures introduced

## Impact

### User-Facing Changes
1. **X-axis Labels**: Now show "Generation Step" instead of "Chat Turn"
2. **Data Point Labels**: Now show "step N" instead of "turn N"
3. **Tooltips**: Updated to reference "step" instead of "turn"
4. **Aborted Steps**: Clearly labeled as "step N: aborted"

### Internal Changes
1. **Variable Names**: More accurate naming (`stepIndex` instead of `turnIndex`)
2. **Comments**: Clearer documentation of what the graph represents
3. **Method Names**: No changes (internal method names unchanged)

## Benefits

1. **Accuracy**: Terminology now accurately reflects what the graph measures
2. **Clarity**: Users understand that each bar represents a generation step, not a conversation turn
3. **Consistency**: All references use consistent terminology
4. **Maintainability**: Clearer code with accurate naming

## Files Modified

1. `c:\AI_Workbench\Workspace\FluxMux.Avalonia\ViewModels\MainViewModel.cs`
2. `c:\AI_Workbench\Workspace\FluxMux.Avalonia\ViewModels\TelemetryGraphViewModel.cs`
3. `c:\AI_Workbench\Workspace\FluxMux.Avalonia\FluxMux.Avalonia.Tests\TelemetryGraphViewModelTests.cs`

## Backward Compatibility

- ✅ **Fully backward compatible**
- ✅ No breaking changes to public APIs
- ✅ Existing functionality preserved
- ✅ Only terminology and labels changed

## Conclusion

The telemetry graph terminology has been successfully updated from "turn" to "step" to accurately reflect that each data point represents a single generation operation. The change improves clarity and accuracy without affecting functionality or breaking existing code.

The graph now correctly communicates to users that it's tracking individual generation steps, which is more precise than the previous "turn" terminology that could be confused with conversation turns.
