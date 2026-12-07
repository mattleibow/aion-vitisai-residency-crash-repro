# Aion 1.1.0.2 + Store WinML AMD NPU EP `2.1000.81.0` Crash Repro (`0xC0000409`)

Minimal standalone C# console repro demonstrating why `AionInstructPreview.Text.LanguageModel.CreateAsync()` crashes with **`0xC0000409` (`STATUS_STACK_BUFFER_OVERRUN`)** on AMD Ryzen AI x64 Copilot+ PCs when Store-delivered **`Microsoft.WinML.AMD.NPU.EP.Framework.2` (`2.1000.81.0`)** is installed alongside OS-bundled **`WindowsWorkload.EP.AMD.VitisAI.Framework.1.8` (`1.8.80.0`)** — plus an in-process `LoadLibrary*` redirector demonstrating the fix.

## Root Cause

1. `ExecutionProviderCatalog` inside Aion `1.1.0.2` enumerates certified providers and selects **`Microsoft.WinML.AMD.NPU.EP.Framework.2_2.1000.81.0_x64__8wekyb3d8bbwe\ExecutionProvider\onnxruntime_vitisai_ep.dll`** (`1.8.0.89`) ahead of OS-installed `WindowsWorkload.EP.AMD.VitisAI.Framework.1.8` (`1.8.80.0`).
2. During NPU compilation (~19 minutes cold), `2.1000.81.0` compiles Aion's graphs under internal profiles `waic_target_vaiml_cpp_me_O3_psu_mf_ctx` and `waic_target_vaiml_cpp_me_O3_psu_mf_itr`. Unlike the older `2_12` profiles (`waic_target_vaiml_cpp_me_psu_mf_2_12_ctx`/`itr`), the `O3_psu_mf_*` profiles **omit `"disable_residency_controller": "1"`** from `provider_options`.
3. When `custom_op.cpp:706` initializes the WAIC runner, `2.1000.81.0`'s `waic_mlir.dll::waic_model_runner_create` unconditionally reads `Runtime.disable_residency_controller` with no default value, emitting:
   ```text
   Aion Instruct Preview: selected EP=VitisAI, Device=NPU, reason=catalog-certified, provider=VitisAIExecutionProvider
   Aion Instruct Preview: cache hit, path=C:\ProgramData\Aion Instruct Preview\Cache\1.1.0.2\VitisAI\x64, key=1.1.0.2+VitisAI+x64
   F... custom_op.cpp:706] waic_model_runner_create failed: No such node (Runtime.disable_residency_controller)
   ```
   and terminating the host process with **`0xC0000409`** (`Faulting module: onnxruntime_vitisai_ep.dll, version: 1.8.0.89`).
4. Setting `VITISAI_EP_PROVIDER_OPTION_disable_residency_controller=1` does not avoid the crash on warm cache hits because the serialized EP context already lacks the node.
5. Redirecting `LoadLibraryW` / `LoadLibraryExW` for `WinML.AMD.NPU.EP` to the OS-installed **`WindowsWorkload.EP.AMD.VitisAI.Framework.1.8` (`1.8.80.0`)** `ExecutionProvider` directory (whose `waic_mlir.dll` does not require `Runtime.disable_residency_controller`) immediately loads the compiled cache and completes `GenerateResponseAsync` (`Status=Complete`).

## Prerequisites

- Windows 11 24H2+ (`26100` / `26300`) on an AMD Ryzen AI Copilot+ PC (`x64`)
- .NET 9 SDK (or newer)
- `Microsoft.AionInstructPreview.Framework.1.0` `1.1.0.2` (`x64`) and `Microsoft.WindowsAppRuntime.2` (`>= 2.0.1.0`) installed (`Run.ps1` automatically downloads and signature-verifies `AionInstructPreview.Text.Framework.1.1.1.nupkg` from the public `v1.1.0.2` release into `./nuget-local/`)

## Steps to Reproduce

```powershell
# 1. Offline binary inspection (no NPU execution required -- prints embedded profile mismatch)
.\Run.ps1 -Mode Inspect

# 2. Reproduce the 0xC0000409 crash and capture OutputDebugString
.\Run.ps1 -Mode Bug

# 3. Run with the 1.8.80.0 EP redirector fix -- succeeds with Status=Complete
.\Run.ps1 -Mode Fix
```

## Observed Output

### `.\Run.ps1 -Mode Bug`
```text
[init] Mode=bug
[bug] Running unmodified path (ExecutionProviderCatalog selects Microsoft.WinML.AMD.NPU.EP.Framework.2 2.1000.81.0)...
[step 1] Calling LanguageModel.CreateAsync() ...
[run] Process PID=63472 exited with -1073740791 (0xC0000409)
=== Captured OutputDebugString lines for PID 63472 ===
  Aion Instruct Preview: selected EP=VitisAI, Device=NPU, reason=catalog-certified, provider=VitisAIExecutionProvider
  Aion Instruct Preview: cache hit, path=C:\ProgramData\Aion Instruct Preview\Cache\1.1.0.2\VitisAI\x64, key=1.1.0.2+VitisAI+x64
  F... custom_op.cpp:706] waic_model_runner_create failed: No such node (Runtime.disable_residency_controller)
```

### `.\Run.ps1 -Mode Fix`
```text
[init] Mode=fix
[fix] Redirecting WinML.AMD.NPU.EP LoadLibrary* calls to C:\Program Files\WindowsApps\WindowsWorkload.EP.AMD.VitisAI.Framework.1.8_1.8.80.0_x64__8wekyb3d8bbwe\ExecutionProvider (patched 3 IAT slot(s))
[step 1] Calling LanguageModel.CreateAsync() ...
[step 2] LanguageModel.CreateAsync() succeeded in 44468.7 ms
[step 3] Calling model.GenerateResponseAsync(...) ...
[step 4] Status=Complete (1099.6 ms): READY
```
