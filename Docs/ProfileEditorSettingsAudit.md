# Model Profiles tab — profile editor settings audit

Scope: the local profile editor (`LocalProfileEditorTemplate` in `Views\MainWindow.axaml`),
the VM properties behind it (`ViewModels\MainViewModel.cs`), and the two runtime arg
builders that consume the saved profile (`Services\FluxMuxRuntimeService.cs` →
`BuildLocalServerArgs`, `Services\BasaltEngineService.cs` → `BuildBasaltArgs`).

No code was changed. This is a read-only report.

---

## 1. Why "Slots" is greyed out on a Basalt profile

### The binding

`Views\MainWindow.axaml` (~offset 61,200, inside the "Fit and memory" group):

```xml
<Grid ... IsEnabled="{Binding LocalVariantMaxRunningAppliesTo,
             Converter={x:Static svc:ServerTypeConverter.Instance},
             ConverterParameter={Binding CurrentServerType}}">
  <TextBlock Text="Slots" />
  <NumericUpDown Minimum="1" Maximum="16" Value="{Binding LocalVariantMaxRunning}" ... />
</Grid>
```

### The chain

| Link | Value for a `.basalt` profile |
|---|---|
| `LocalVariantMaxRunningAppliesTo` | `ServerType.Basalt` (hard-coded, `MainViewModel.cs` ~125,600) |
| `CurrentServerType` | `"Basalt"` (`IsLocalVariantBasalt ? "Basalt" : ...`) |
| `ServerTypeConverter.Convert` | parses `"Basalt"` → `ServerType.Basalt` |
| `ServerTypeFlags.AppliesTo(Basalt, Basalt)` | `true` |

**So the converter is not the problem — it returns `true`.** The control is greyed out
because of an *outer* gate, not this one.

### The actual cause

The whole left-hand column of the editor is wrapped in:

```xml
<StackPanel Grid.Column="0" Width="{DynamicResource FluxProfileWizardWidth}"
            Spacing="8" IsEnabled="{Binding IsLocalVariantEditable}">
```

`IsLocalVariantEditable` comes from `UpdateVariantEditability()`:

```csharp
IsLocalVariantEditable = activeLocal is null
    ? !string.Equals(SelectedLocalVariant, BaseVariantDisplayName, ...)
    : activeLocal.IsEditable;
```

A `.basalt` model profile is being opened as the **base** variant (or its tree item
reports `IsEditable == false`), so the entire column — Slots included — is disabled.
Every other control in that column is greyed out at the same time.

**How to confirm in 10 seconds:** if *all* fields on the page are greyed (Context,
Temp, KV key, GPU mode, everything), it is `IsLocalVariantEditable`, not the Slots
gate. If *only* Slots is greyed while the rest are live, then `CurrentServerType` is
not resolving to `"Basalt"` — see §2.

### The secondary bug that will bite you next

Even once the column is editable, the Slots gate is **inert**, because
`LocalVariantMaxRunningAppliesTo` is a plain expression-bodied property:

```csharp
public ServerType LocalVariantMaxRunningAppliesTo => ServerType.Basalt;
```

It is **not** an `[ObservableProperty]` and nothing ever raises
`PropertyChanged` for it. `CurrentServerType` has the same problem. Avalonia caches
the converter result for the lifetime of the binding, so the value is computed once
against whatever `IsLocalVariantBasalt` happened to be at first render — and
`IsLocalVariantBasalt` is only assigned inside `RefreshLocalVisionHint()`, which runs
*after* the form is hydrated.

The result: the Slots/Multi-user gating does not reliably follow the selected model.
It is effectively frozen at first render.

---

## 1a. CONFIRMED root cause (verified against source + live config)

The chain is now proven end to end, not deduced:

1. `ServerTypeConverter.Convert` (`Services\ServerTypeFlags.cs:73-95`) is **correct**.
   `AppliesTo(Basalt, Basalt)` → `appliesTo == currentServerType` → **`true`**.
   The Slots binding is *not* the cause. Confirmed by reading the converter.
2. `UpdateVariantEditability()` (`ViewModels\MainViewModel.cs`) sets:
   `IsLocalVariantEditable = activeLocal is null ? <name check> : activeLocal.IsEditable`
3. `CloudVariantTreeItemViewModel.IsEditable => !IsBase || IsUnlocked`
   (`ViewModels\CloudVariantTreeItemViewModel.cs:181`)
4. `RefreshLocalVariantTreeItems()` computes `isBase` from the variant name:
   `variant.Equals(designatedDefault) || (no designatedDefault && IsModelDefaultProfile(...))`
   and passes `isUnlocked: IsProfileDefaultUnlocked(settings)`.
5. `IsProfileDefaultUnlocked` returns **`false`** when the key is absent.
6. `RefreshLocalVariantTreeItems` is called from `UpdateVariantTree` **before**
   `UpdateVariantEditability()` — so the locked state is what the editor sees.

**Therefore: a profile whose variant name is the model's designated default, and which
has no `ProfileDefaultUnlocked` key, is `IsBase=true, IsUnlocked=false` →
`IsEditable=false` → `IsLocalVariantEditable=false` → the entire left column is
disabled, Slots included.**

This is **by design**, not a bug. The padlock toggle (`ShowDefaultLockToggle => IsBase`)
is the intended escape hatch, and `SaveLocalVariantSettings` says so explicitly:
*"Unlock this default first, or Make New Variant to create an editable model profile
variant."*

### Corroborating test
`FluxMux.Avalonia.Tests\ProfileVariantEditabilityTests.cs:218`
`Locked_default_stays_read_only_when_expanded` asserts exactly this:
`isBase: true` + expanded + selected → `IsEditable == false`.
And `Unlocked_default_can_be_edited_and_deleted_when_expanded` (line 235) asserts the
inverse. The behaviour is intentional and covered by tests.

### Live config check (`%APPDATA%\AI-FluxMux\fluxmux_config.json`)
- `LocalEngine` = `llama-server`
- `LocalProfiles` keys: `Local Balanced::(defaults)`,
  `Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf::(defaults)`,
  `Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf::temp`,
  `Inkling-2-Mini-Unbound-v3-Q8_0.gguf::(defaults)`,
  `Inkling-2-Mini-Unbound-v3-Q4_K_M.gguf::(defaults)`
- **No `.basalt` profile exists**, and `C:\AI_Workbench\Models\` contains **no `.basalt`
  files**. `BasaltExecutablePath` is empty.

So the Basalt profile the user is editing is not in this config — it was either created
in a different profile store, or the observation predates this config. **The most likely
explanation is that the profile being edited is a `(defaults)` row**, which is locked
until the padlock is clicked.

### CONFIRMED (user: the running profile is an unlocked COPY of the default)

Hypothesis (a) is ruled out. The defect is in **`FindLocalModelDefaultVariantName`**
(`ViewModels\MainViewModel.cs:27558`):

```csharp
return builtinDefault ?? namedDefault;
```

`builtinDefault` is set whenever **any** variant of the model is named `(defaults)`.
So as long as a `(defaults)` row exists for the model, this returns `"(defaults)"`
and the caller computes:

```csharp
var designatedDefault = FindLocalModelDefaultVariantName(model);   // "(defaults)"
var isBase = variant.Equals(designatedDefault, ...)                // only true for the
    || (string.IsNullOrWhiteSpace(designatedDefault) && ...);      // (defaults) row itself
```

For a **copy** (`variant != "(defaults)"`) this yields `isBase = false` →
`IsEditable = !IsBase || IsUnlocked` = **`true`**. So the copy *should* be editable.

**The live config proves the copy carries no default metadata:**

| Profile key | `IsModelDefault` | `DefaultUnlocked` |
|---|---|---|
| `Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf::(defaults)` | `True` | `true` |
| `Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf::temp` | *(absent)* | *(absent)* |

`temp` is a genuine copy with no `IsModelDefault`/`DefaultUnlocked`, and
`RefreshLocalVariantTreeItems` calls `ClearModelDefaultMetadata(settings)` on it
because `!isBase`. So `IsEditable` should be `true` for `temp`.

**Therefore the grey-out is NOT coming from `IsEditable` on the copy.** The remaining
suspect is row resolution, not editability:

`UpdateVariantEditability()` (line 23333) does:

```csharp
var activeLocal = ResolveActiveEditorItem(LocalVariantTreeItems, SelectedLocalVariantItem);
IsLocalVariantEditable = activeLocal is null ? <name check> : activeLocal.IsEditable;
```

and `VariantTreeSelection.ResolveActive` (`ViewModels\VariantTreeSelection.cs:8-18`) is:

```csharp
if (selected is { IsExpanded: true }) return selected;
return items.FirstOrDefault(item => item.IsExpanded) ?? selected;
```

**If `SelectedLocalVariantItem` is not the expanded row — or is null/stale — the
fallback `items.FirstOrDefault(item => item.IsExpanded)` can return the locked
`(defaults)` row**, whose `IsEditable` is `false`. That would grey out the whole
column while the user is looking at an editable copy.

`RefreshLocalVariantTreeItems()` **rebuilds `LocalVariantTreeItems` from scratch**
(`LocalVariantTreeItems.Clear()` then re-`Add`), so every `CloudVariantTreeItemViewModel`
is a **new instance**. Any `SelectedLocalVariantItem` still pointing at a pre-rebuild
instance is no longer `ReferenceEquals` to anything in the new collection — and
`ResolveActive`'s `ReferenceEquals`-free fallback then picks whichever row happens to
be expanded first in the rebuilt list.

### Verdict
**This is a real bug, and it is not in the Slots binding.** Two candidate mechanisms,
both outside the converter:

1. **Stale row instance after tree rebuild** — `SelectedLocalVariantItem` points at a
   discarded instance; `ResolveActive` falls back to `FirstOrDefault(IsExpanded)` and
   can land on the locked `(defaults)` row.
2. **`IsLocalVariantEditable` never re-notified** — it *is* `[ObservableProperty]`, so
   this is less likely, but `UpdateVariantEditability()` is only called from a handful
   of paths; if the tree rebuild doesn't trigger it, the flag keeps its previous value.

### What would settle it
Log `activeLocal?.Name`, `activeLocal?.IsEditable`, and
`ReferenceEquals(SelectedLocalVariantItem, activeLocal)` at the top of
`UpdateVariantEditability()`. If `activeLocal.Name` is `(defaults)` while the user is
editing a copy, mechanism 1 is confirmed.

**No code changed.** Fix belongs in `ResolveActive`/tree-rebuild re-assertion, not in
the Slots binding or `ServerTypeConverter`.

---

## 2. Wrong enable/disable handling

### 2a. Dead gating properties — declared, never bound

These eight properties exist in `MainViewModel.cs` (~126,600–127,900) with doc
comments that say "Greyed out for Basalt", but **`MainWindow.axaml` contains zero
references to any of them**:

| Property | Bound in XAML? |
|---|---|
| `IsFlashAttentionEnabled` | **no** |
| `IsCacheReuseEnabled` | **no** |
| `IsCacheRamEnabled` | **no** |
| `IsSwaFullEnabled` | **no** |
| `IsBatchSizeEnabled` | **no** |
| `IsUbatchSizeEnabled` | **no** |
| `IsThreadsBatchEnabled` | **no** |
| `IsGpuOffloadModeEnabled` | **no** |
| `IsFitVramEnabled` | yes (1×, "Fit VRAM") |

Consequence: **Flash, Cache reuse, Cache RAM, SWA full, Batch size, Micro-batch,
Batch threads and GPU mode are all fully editable on a Basalt profile**, even though
`BuildBasaltArgs` reads none of them. Basalt only consumes:

```
BasaltExpertCache, BasaltExpertProfilePath, BasaltMaxRunning, BasaltMmapExperts,
BasaltResidentExperts, BasaltSpec, LocalKvCacheTypeK, LocalMainGpu,
LocalRopeScale, LocalRopeScaling, OverrideContext
```

(plus `LocalVisionEnabled` via the `--vision dynamic` flag). Everything else the
editor writes for a Basalt profile is silently dropped at launch.

### 2b. YaRN / "Extend context into RAM" — NOT a bug (corrected 9 Dec)

**Correction.** An earlier draft of this audit called the Basalt gating of the YaRN
checkbox a regression. That was wrong. The user's domain knowledge and the code agree:

- `LocalVariantExtendContextIntoRamAppliesTo => ServerType.Both` — YaRN *is* applicable
  to both engines. `BuildBasaltArgs` genuinely honours it: when `useYarn` is true it
  writes `rope-scaling` / `rope-scale` into the Basalt model entry
  (`Services\BasaltEngineService.cs:664-667`).
- **But YaRN is not *useful* on Basalt**, because Basalt models ship with large native
  context (262K–1M). The code says so explicitly
  (`BasaltEngineService.cs:611-615`): *"Many Basalt models already ship with large
  native context (262K-1M), so this is a no-op for most profiles; it only activates
  when the user has raised Context past the native window and ticked the YaRN
  checkbox."*
- The guard already exists: `LocalPrioritySettingsCalculator.YarnAddsNothing`
  (`Services\LocalPrioritySettingsCalculator.cs:582`) returns true when the ticked
  Context fits the native window, and `UntickYarnThatAddsNothing()`
  (`MainViewModel.cs:16771`) unticks it on Save with an explanatory note.
  `UpdateYarnAddsNothingNote()` shows the same note live while editing.

So the current UI gate (`IsEnabled="{Binding IsLocalVariantLlamaServer}"`) is a
**deliberate, defensible choice**: hide a control that is a no-op for the engine in
question, rather than expose it and rely on the untick-on-save note. The VM's
`ServerType.Both` documents *capability*, not *usefulness* — the two are not in
conflict.

**Remaining nit (minor):** the YaRN max-context combo inherits the same gate via
`IsVisible="{Binding LocalVariantExtendContextIntoRam}"`, and
`LocalVariantYarnMaxContextAppliesTo => ServerType.Both` is declared but never bound
(0 XAML references). Same dead-property pattern as §2a, but harmless given the above.

**Do not "fix" 2b.** Re-gating YaRN to `ServerType.Both` would expose a control that
does nothing for most Basalt profiles.

### 2d. Slots vs Multi-user — mutually exclusive gates, both inert

| Control | Gate | Intended for |
|---|---|---|
| Slots | `LocalVariantMaxRunningAppliesTo` → `Basalt` | Basalt only |
| Multi-user | `LocalVariantMultiUserModeAppliesTo` → `LlamaServer` | llama-server only |

The design is correct (they are the two engines' names for the same concept —
`BasaltMaxRunning` vs `LocalMultiUserMode` → `--parallel 4/1`). Both gates are
inert for the reason in §1. Note also that `BuildLocalServerArgs` maps
`LocalMultiUserMode` to `--parallel 4` when Enabled and `1` otherwise, and only adds
`--slots`/`--no-slots` as a side effect — so on llama-server the "Slots" number is
never used at all, which is the intent.


---

## 3. Settings consumed at runtime but missing from the UI

Read by `BuildLocalServerArgs` but with no control on the page:

| Key | Runtime effect |
|---|---|
| `LocalCachePrompt` | `--no-cache-prompt` |
| `LocalWarmup` | `--warmup` |
| `LocalContextShift` | `--ctx-shift` |
| `LocalNoWebUi` | `--no-webui` / `--no-ui` |
| `LocalMetrics` | `--metrics` |
| `LocalTimeout` | `--timeout` |
| `LocalThreadsHttp` | `--threads-http` |
| `LocalCpuMask` | `--cpu-mask` |
| `LocalCpuRange` | `--cpu-range` |
| `LocalPrio` | `--prio` |
| `LocalRepeatPenalty` | `--repeat-penalty` |
| `LocalFrequencyPenalty` | `--frequency-penalty` |
| `LocalRepeatLastN` | `--repeat-last-n` |
| `LocalReasoningEffort` | `--reasoning-effort` |
| `LocalReasoningPreserve` | `--reasoning-preserve` / `--no-reasoning-preserve` |
| `LocalJinja` | `--jinja` / `--no-jinja` |
| `LocalChatTemplateKwargs` | `--chat-template-kwargs` |
| `LocalLoadMode` | `--load-mode` |
| `LocalNCpuMoE` | `--n-cpu-moe` |
| `LocalLoraPath` | `--lora` |
| `LocalImageMinTokens` | `--image-min-tokens` |
| `LocalSpecDraftKvK` / `LocalSpecDraftKvV` | `--spec-draft-type-k` / `-v` |

None of these are written by `WriteLocalVariantSettingsFields` either, so they can
only be set by hand-editing the config JSON. Note the sampling group is half-done:
Top-k, Top-p, Min-p and Presence are exposed, but Repeat/Frequency penalty and
Repeat-last-n are not. Likewise `LocalReasoning` and `LocalReasoningBudget` are
exposed but `LocalReasoningEffort` is not.

### Basalt-only keys with no UI at all

Read by `BuildBasaltArgs`, not written by the editor, not on the page:

| Key | Effect |
|---|---|
| `BasaltResidentExperts` | `engine.resident-experts` |
| `BasaltMmapExperts` | `--mmap-experts` + `engine.mmap-experts` |
| `BasaltExpertProfilePath` | `engine.expert-profile` |
| `BasaltExpertCache` | `engine.expert-cache` |
| `BasaltSpec` | `--spec 1` when false |

The `BasaltMmapExperts` comment is explicit that it must be enabled per-profile for
MoE models on small cards, and `BasaltExpertCache` is the documented fix for the
"needs the profile-filled VRAM expert tier" error. Neither is reachable from the UI.

---

## 4. Recommended fixes

1. **`MainViewModel.cs` ~125,600 / ~126,400** — make the applicability properties
   observable so the gates actually re-evaluate:
   ```csharp
   [NotifyPropertyChangedFor(nameof(CurrentServerType))]
   [ObservableProperty] public partial bool IsLocalVariantBasalt { get; set; }
   ```
   and raise `OnPropertyChanged(nameof(CurrentServerType))` plus
   `OnPropertyChanged(nameof(LocalVariantMaxRunningAppliesTo))` at the end of
   `RefreshLocalVisionHint()`.

2. ~~**`MainWindow.axaml` ~16,200** — change the YaRN checkbox gate~~ **RETRACTED.**
   See §2b (corrected 9 Dec). The Basalt gate is deliberate: YaRN is a no-op for
   models with large native context, and `UntickYarnThatAddsNothing()` already handles
   the edge case. Do not re-gate to `ServerType.Both`.

3. **`MainWindow.axaml`** — bind the eight dead `Is*Enabled` properties (§2a) to the
   Flash / Cache reuse / Cache RAM / SWA full / Batch size / Micro-batch / Batch
   threads / GPU mode rows, so they grey out for Basalt as their doc comments intend.

4. **`MainViewModel.cs` `WriteLocalVariantSettingsFields` / `BuildLocalVariantSettingsObject`**
   — add the Basalt keys (§3) if they are meant to be user-settable, and add the
   matching controls; otherwise document them as config-file-only.

5. **Verify §1 first.** Before any of the above, confirm whether the Basalt profile
   is opening as a non-editable base variant. If it is, the Slots control is a
   symptom of `IsLocalVariantEditable`, and the fix belongs in
   `UpdateVariantEditability()` / `CloudVariantTreeItemViewModel.IsEditable`, not in
   the Slots binding.

