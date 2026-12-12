# Batch Update Issues - Status Summary

**Date:** 2026-12-12  
**Branch:** main (1 commit ahead of origin)

## Issues Reported

1. **Batch update of llama-server appeared to succeed but version didn't change**
2. **Updater dialog is resizable, but terminal window doesn't resize to follow**
3. **'Restart AI-FluxMux' button appears after first update in batch, before rest are done**
4. **Qwen basalt model no longer loads after update**
5. **Llama server models load but appear not to respond to anything**

## Status

### ✅ FIXED: Batch Update Restart Button Timing

**Problem:** The "Restart AI-FluxMux" button appeared after the first component finished in a batch update, before the remaining components completed.

**Solution:** Implemented `SuppressFinish` property in `UpdaterForm`:
- Added `SuppressFinish` boolean property to control when the restart button appears
- Batch updater sets `SuppressFinish = true` before running each component
- Each component's `Finish()` call records the result but doesn't enable the button
- After all components complete, `PrintBatchReport()` clears `SuppressFinish` and calls `Finish()` once
### ✅ FIXED: Llama-Server Batch Update Not Actually Updating

**Problem:** During a batch update, llama-server appeared to update (no errors reported), but on restarting, the version number had not changed. Single updates worked correctly.

**Root Cause:** The old implementation moved the live install directory to backup, then copied the new files directly into the live directory. If the copy failed or was interrupted, the live directory could be left with old files while the backup had new files, causing the version to appear unchanged.

**Solution:** Implemented atomic staging approach:
1. **Stage first:** Copy new files to a temporary staging directory
2. **Verify:** Check that the staged build is actually newer than the installed build
3. **Swap atomically:** Only after verification, move old install to backup and staged tree to live
4. **Restore CUDA DLLs:** Copy any CUDA DLLs not in the new zip from the old install to the staged tree
5. **Rollback on failure:** If any step fails, restore the old install

**Files Changed:**
- `FluxMux.Updates.Core/LlamaServerUpdateService.cs` - Complete rewrite of update logic with staging
- `FluxMux.Updates/Program.cs` - Pass `installedBuild` parameter to verify version advancement

### ✅ FIXED: Basalt Data Folder Merge Logic

**Problem:** After a basalt update, the Qwen basalt model no longer loaded. This was likely caused by the data folder merge logic overwriting or deleting user data (expert profiles).

**Solution:** Improved merge logic to preserve user data:
- **New release files win:** Files shipped in the new release replace existing files
- **User data preserved:** Files NOT in the new release are kept (expert profiles, local fixtures)
- **Backup before merge:** Existing data folder is backed up before merging
- **Generic rule:** No per-model special-casing; works for any model's data

**Files Changed:**
- `FluxMux.Updates/Program.cs` - Rewrote `CopyBasaltDataFolder()` with proper merge logic
- Button now appears exactly once at the end of the batch

**Files Changed:**
- `FluxMux.Updates/UpdaterForm.cs` - Added `SuppressFinish` property
- `FluxMux.Updates/Program.cs` - Set/clear `SuppressFinish` around batch execution