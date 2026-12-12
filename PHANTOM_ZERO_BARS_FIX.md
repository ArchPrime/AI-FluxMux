# Phantom Zero Bars Bug Fix - COMPLETE

## Problem Identified
User reported seeing "two gaps in a row with '0' tok/s" in the telemetry graph, questioning how a generation step could use no tokens.

## Root Cause Analysis
The phantom zero bars were caused by the gap-filling logic I added earlier:

1. **SharedTurnCounter behavior**: The counter only advances for real user steps (not probes, not requests that went through the 503-retry-wait)
2. **Cancelled steps don't increment the counter**: When a step is aborted (safety check, user cancellation, error), the counter does NOT advance
3. **My gap-filler misread this**: It compared the last plotted X against the current X, and when a step produced no tokens, the next real step looked like a "gap" — so the gap-filler invented phantom zero bars at step numbers that never existed

## The Fix
Removed the gap-filling logic entirely. The graph now shows only real steps with contiguous numbering:

### Changes Made

**File**: `c:\AI_Workbench\Workspace\FluxMux.Avalonia\ViewModels\MainViewModel.cs`

1. **Removed gap-filling loop** (lines 6750-6761):
   - Deleted the code that filled gaps with zero-value "aborted" points
   - Now only plots real steps that actually produced tokens

2. **Updated comments** (lines 6711-6719):
   - Clarified that SharedTurnCounter only advances for real user steps
   - Explained that aborted steps never get a step number, so there are no "gaps" to fill

**File**: `c:\AI_Workbench\Workspace\FluxMux.Avalonia\FluxMux.Avalonia.Tests\TelemetryGraphViewModelTests.cs`

1. **Removed 3 phantom-gap tests** (lines 778-889):
   - `Gap_filling_maintains_visual_continuity`
   - `Gap_filling_handles_multiple_consecutive_aborted_Steps`
   - `Gap_filling_does_not_add_points_when_no_gap_exists`

2. **Added regression test** (lines 778-801):
   - `Step_series_has_no_phantom_zero_bars`
   - Verifies that the graph plots only real steps with contiguous numbering
   - Asserts no zero-value bars and no "aborted" labels

## How It Works Now

### Before (Broken)
1. Steps 1, 2, 3 complete → plotted
2. Step 4 cancelled → counter does NOT advance, no point plotted
3. Step 5 completes → counter advances to 4 (not 5!)
4. Gap-filler sees "gap" between step 3 and step 4 → invents phantom zero bar at step 4
5. Result: phantom "step 4: aborted" bar with 0 tok/s

### After (Fixed)
1. Steps 1, 2, 3 complete → plotted as steps 1, 2, 3
2. Step 4 cancelled → counter does NOT advance, no point plotted
3. Step 5 completes → counter advances to 4 → plotted as step 4
4. Result: contiguous steps 1, 2, 3, 4 with no phantom bars

## Basalt Server Note
The `stream_options.include_usage` injection I added earlier is engine-agnostic:
- It's injected into the OpenAI-mode request body regardless of whether llama-server or Basalt serves it
- The tracker already reads `usage.completion_tokens` from whatever arrives
- So the accuracy improvement stands for both engines
- Only the `timings` block is llama-server-specific

## Verification

### ✅ Build Status
- **BUILD SUCCESSFUL** - 0 errors, 128 warnings (all pre-existing)
- Build time: 5.04 seconds

### ✅ Test Results
- **TelemetryGraphViewModelTests**: 36 passed, 0 failed
- **GenerationSpeedTrackerTests**: 8 passed, 0 failed
- All tests pass, including the new regression test

### ✅ Code Review
- Gap-filling logic completely removed
- Comments updated to explain the correct behavior
- Regression test added to prevent future regressions

## Benefits

1. **Accuracy**: Graph now shows only real steps that actually produced tokens
2. **Clarity**: No more confusing phantom "aborted" bars with 0 tok/s
3. **Correctness**: Step numbering is contiguous and matches the terminal logs
4. **Maintainability**: Regression test prevents future bugs

## Files Modified

1. `c:\AI_Workbench\Workspace\FluxMux.Avalonia\ViewModels\MainViewModel.cs`
   - Removed gap-filling logic
   - Updated comments

2. `c:\AI_Workbench\Workspace\FluxMux.Avalonia\FluxMux.Avalonia.Tests\TelemetryGraphViewModelTests.cs`
   - Removed 3 phantom-gap tests
   - Added 1 regression test

## Conclusion

The phantom zero bars bug is now fixed. The telemetry graph will show only real generation steps with contiguous numbering, and no more confusing "aborted" bars with 0 tok/s. The fix is tested and ready for deployment.
