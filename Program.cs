using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AionInstructPreview.Text;

internal static class Program
{
    private const string AionFamily = "Microsoft.AionInstructPreview.Framework.1.0_8wekyb3d8bbwe";
    private const string War2Family = "Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe";
    private const int ArchX64 = 0x4;
    private const int LifetimeProcess = 0;
    private const uint PageReadWrite = 0x04;
    private const uint LoadWithAlteredSearchPath = 0x00000008;

    private static string? s_vitis18EpDir;

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint uMode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern unsafe IntPtr LoadLibraryW(ushort* lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern unsafe IntPtr LoadLibraryExW(ushort* lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr lpAddress, nuint dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int TryCreatePackageDependency(
        IntPtr user, string packageFamilyName, ulong minVersion, int processorArchitectures,
        int lifetimeKind, string? lifetimeArtifact, int options, out IntPtr packageDependencyId);

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AddPackageDependency(
        IntPtr packageDependencyId, int rank, int options, out IntPtr packageDependencyContext, out IntPtr packageFullName);

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern unsafe int FindPackagesByPackageFamily(
        string packageFamilyName, uint packageFilters, ref uint count, IntPtr packageFullNames,
        ref uint bufferLength, char* buffer, IntPtr packageProperties);

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string packageFullName, ref uint pathLength, StringBuilder? path);

    public static async Task<int> Main(string[] args)
    {
        // Avoid blocking on Windows Error Reporting UI dialog when 0xC0000409 occurs in --mode bug
        SetErrorMode(0x0001 | 0x0002);
        Console.OutputEncoding = new UTF8Encoding(false);

        string mode = GetArg(args, "--mode") ?? "bug";
        if (string.Equals(mode, "inspect", StringComparison.OrdinalIgnoreCase))
        {
            return InspectInstalledEpBinaries();
        }

        string aionPkg = AddDynamicDep(AionFamily, (1UL << 48) | (1UL << 32), rank: -10);
        string warPkg = AddDynamicDep(War2Family, (2UL << 48) | (1UL << 16), rank: 0);
        Console.WriteLine($"[init] Mode={mode}");
        Console.WriteLine($"[init] Dynamic dependencies: {aionPkg} (rank=-10), {warPkg} (rank=0)");

        if (string.Equals(mode, "fix", StringComparison.OrdinalIgnoreCase))
        {
            string? ep18Dir = FindOsVitisAi18EpDirectory();
            if (ep18Dir is null)
            {
                Console.Error.WriteLine("[fix] WindowsWorkload.EP.AMD.VitisAI.Framework.1.8 (>= 1.8.80.0) was not found under WindowsApps.");
                return 2;
            }

            string? aionDir = FindPackageInstallDirByFamily(AionFamily);
            if (aionDir is null)
            {
                Console.Error.WriteLine("[fix] Microsoft.AionInstructPreview.Framework.1.0 install directory not found.");
                return 2;
            }

            s_vitis18EpDir = ep18Dir;
            int patched = InstallVitis18Redirector(aionDir);
            Console.WriteLine($"[fix] Redirecting WinML.AMD.NPU.EP LoadLibrary* calls to {ep18Dir} (patched {patched} IAT slot(s))");
        }
        else
        {
            Console.WriteLine("[bug] Running unmodified path (ExecutionProviderCatalog selects Microsoft.WinML.AMD.NPU.EP.Framework.2 2.1000.81.0)...");
        }

        Console.WriteLine("[step 1] Calling LanguageModel.CreateAsync() ...");
        var sw = Stopwatch.StartNew();
        using var model = await LanguageModel.CreateAsync();
        sw.Stop();

        // Refresh stdout/stderr in case native initialization replaced standard handles
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        Console.WriteLine($"[step 2] LanguageModel.CreateAsync() succeeded in {sw.Elapsed.TotalMilliseconds:F1} ms");

        using var context = model.CreateContext();
        var options = new LanguageModelOptions { Temperature = 0.2f, TopP = 0.9f, TopK = 40 };
        Console.WriteLine("[step 3] Calling model.GenerateResponseAsync(...) ...");
        var genSw = Stopwatch.StartNew();
        var result = await model.GenerateResponseAsync(context, "Reply with the single word READY.", options);
        genSw.Stop();

        Console.WriteLine($"[step 4] Status={result.Status} ({genSw.Elapsed.TotalMilliseconds:F1} ms): {result.Text}");
        return result.Status == LanguageModelResponseStatus.Complete ? 0 : 1;
    }

    private static int InspectInstalledEpBinaries()
    {
        Console.WriteLine("=== Offline Inspection of Installed AMD VitisAI Execution Providers ===");

        string? storeEp2Dir = FindPackageInstallDirByFamily("Microsoft.WinML.AMD.NPU.EP.Framework.2_8wekyb3d8bbwe")
            ?? FindPackageInstallDirByFamily("MicrosoftCorporationII.WinML.AMD.NPU.EP.1.8_8wekyb3d8bbwe");
        string? osEp18Dir = FindOsVitisAi18EpDirectory();

        Console.WriteLine($"Store WinML EP 2 : {storeEp2Dir ?? "(not found)"}");
        Console.WriteLine($"OS Workload EP 1.8: {osEp18Dir ?? "(not found)"}");

        if (storeEp2Dir is not null)
        {
            string mlir2 = Path.Combine(storeEp2Dir, "ExecutionProvider", "waic_mlir.dll");
            string ep2 = Path.Combine(storeEp2Dir, "ExecutionProvider", "onnxruntime_vitisai_ep.dll");
            if (File.Exists(mlir2))
            {
                bool hasResNode = FileContainsAscii(mlir2, "Runtime.disable_residency_controller");
                Console.WriteLine($"  [2.x waic_mlir.dll] Requires 'Runtime.disable_residency_controller': {hasResNode}");
            }
            if (File.Exists(ep2))
            {
                Console.WriteLine("  [2.x onnxruntime_vitisai_ep.dll] Embedded O3_psu_mf vs 2_12 profile check:");
                PrintEmbeddedProfileComparison(ep2);
            }
        }

        if (osEp18Dir is not null)
        {
            string mlir18 = Path.Combine(osEp18Dir, "waic_mlir.dll");
            if (File.Exists(mlir18))
            {
                bool hasResNode = FileContainsAscii(mlir18, "Runtime.disable_residency_controller");
                Console.WriteLine($"  [1.8 waic_mlir.dll] Requires 'Runtime.disable_residency_controller': {hasResNode}");
            }
        }

        return 0;
    }

    private static void PrintEmbeddedProfileComparison(string epDllPath)
    {
        using var fs = File.OpenRead(epDllPath);
        byte[] buf = new byte[8 * 1024 * 1024];
        long offset = 0;
        while (true)
        {
            int read = fs.Read(buf, 0, buf.Length);
            if (read <= 0) break;
            string chunk = Encoding.ASCII.GetString(buf, 0, read);
            int idx = chunk.IndexOf("\"name\": \"waic_target_vaiml_cpp_me_psu_mf_2_12_ctx\"", StringComparison.Ordinal);
            if (idx >= 0)
            {
                int start = Math.Max(0, idx - 40);
                int len = Math.Min(2400, chunk.Length - start);
                string snippet = chunk.Substring(start, len);
                foreach (string line in snippet.Split('\n'))
                {
                    string trimmed = line.TrimEnd('\r');
                    if (trimmed.Contains("waic_target_vaiml", StringComparison.Ordinal) ||
                        trimmed.Contains("disable_residency_controller", StringComparison.Ordinal))
                        Console.WriteLine("    " + trimmed.Trim());
                }
                return;
            }
            if (read < buf.Length) break;
            offset += read - 4096;
            fs.Position = offset;
        }
    }

    private static bool FileContainsAscii(string path, string needle)
    {
        byte[] bytes = File.ReadAllBytes(path);
        return Encoding.ASCII.GetString(bytes).Contains(needle, StringComparison.Ordinal);
    }

    private static string? FindOsVitisAi18EpDirectory()
    {
        string? dir = FindPackageInstallDirByFamily("WindowsWorkload.EP.AMD.VitisAI.Framework.1.8_8wekyb3d8bbwe");
        return dir is not null ? Path.Combine(dir, "ExecutionProvider") : null;
    }

    private static unsafe string? FindPackageInstallDirByFamily(string familyName)
    {
        // PACKAGE_FILTER_HEAD (0x10) | PACKAGE_FILTER_DIRECT (0x20) | PACKAGE_FILTER_RESOURCE (0x40) | PACKAGE_FILTER_BUNDLE (0x80) | PACKAGE_INFORMATION_BASIC (0x0)
        // Use 0x00000010 | 0x00000020 | 0x00040000 (PACKAGE_FILTER_STATIC) | 0x00080000 (PACKAGE_FILTER_DYNAMIC) -> 0 (all packages for user: PACKAGE_FILTER_HEAD=0x10 or 0x30)
        // Passing filter = 0x00000000 returns main/framework packages if we include PACKAGE_FILTER_HEAD | PACKAGE_FILTER_DIRECT (0x30) or 0x00000020:
        foreach (uint filter in new uint[] { 0x00000030u, 0x00000010u, 0x00040000u })
        {
            uint count = 0;
            uint bufLen = 0;
            int rc = FindPackagesByPackageFamily(familyName, filter, ref count, IntPtr.Zero, ref bufLen, null, IntPtr.Zero);
            if (count == 0) continue;

            IntPtr ptrs = Marshal.AllocHGlobal((int)(count * IntPtr.Size));
            char[] chars = new char[bufLen];
            try
            {
                fixed (char* pChars = chars)
                {
                    rc = FindPackagesByPackageFamily(familyName, filter, ref count, ptrs, ref bufLen, pChars, IntPtr.Zero);
                    if (rc != 0 || count == 0) continue;

                    var fullNames = new List<string>();
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr strPtr = Marshal.ReadIntPtr(ptrs, i * IntPtr.Size);
                        string? fn = Marshal.PtrToStringUni(strPtr);
                        if (!string.IsNullOrEmpty(fn) && fn.Contains("_x64_", StringComparison.OrdinalIgnoreCase))
                            fullNames.Add(fn);
                    }

                    string? chosen = fullNames.OrderByDescending(s => s, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                    if (chosen is not null)
                    {
                        uint pathLen = 0;
                        _ = GetPackagePathByFullName(chosen, ref pathLen, null);
                        if (pathLen > 0)
                        {
                            var sb = new StringBuilder((int)pathLen);
                            if (GetPackagePathByFullName(chosen, ref pathLen, sb) == 0)
                                return sb.ToString();
                        }
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptrs);
            }
        }
        return null;
    }

    private static unsafe int InstallVitis18Redirector(string aionDir)
    {
        IntPtr hOrt = NativeLibrary.Load(Path.Combine(aionDir, "onnxruntime.dll"));
        IntPtr hMuf = NativeLibrary.Load(Path.Combine(aionDir, "muffinapi.dll"));
        IntPtr pHookW = (IntPtr)(delegate* unmanaged[Stdcall]<ushort*, IntPtr>)&HookedLoadLibraryW;
        IntPtr pHookExW = (IntPtr)(delegate* unmanaged[Stdcall]<ushort*, IntPtr, uint, IntPtr>)&HookedLoadLibraryExW;

        int patched = 0;
        patched += PatchIat(hOrt, "LoadLibraryW", pHookW);
        patched += PatchIat(hOrt, "LoadLibraryExW", pHookExW);
        patched += PatchIat(hMuf, "LoadLibraryW", pHookW);
        patched += PatchIat(hMuf, "LoadLibraryExW", pHookExW);
        return patched;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe IntPtr HookedLoadLibraryW(ushort* lpLibFileName)
    {
        if (lpLibFileName != null && TryMapPath(Marshal.PtrToStringUni((IntPtr)lpLibFileName), out string mapped))
        {
            fixed (char* p = mapped)
                return LoadLibraryExW((ushort*)p, IntPtr.Zero, LoadWithAlteredSearchPath);
        }
        return LoadLibraryW(lpLibFileName);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe IntPtr HookedLoadLibraryExW(ushort* lpLibFileName, IntPtr hFile, uint dwFlags)
    {
        if (lpLibFileName != null && TryMapPath(Marshal.PtrToStringUni((IntPtr)lpLibFileName), out string mapped))
        {
            uint flags = dwFlags == 0 ? LoadWithAlteredSearchPath : dwFlags;
            fixed (char* p = mapped)
                return LoadLibraryExW((ushort*)p, hFile, flags);
        }
        return LoadLibraryExW(lpLibFileName, hFile, dwFlags);
    }

    private static bool TryMapPath(string? requested, out string mapped)
    {
        mapped = string.Empty;
        if (string.IsNullOrEmpty(requested) || s_vitis18EpDir is null)
            return false;

        if (requested.Contains("WinML.AMD.NPU.EP", StringComparison.OrdinalIgnoreCase))
        {
            string candidate = Path.Combine(s_vitis18EpDir, Path.GetFileName(requested));
            if (File.Exists(candidate))
            {
                mapped = candidate;
                return true;
            }
        }
        return false;
    }

    private static unsafe int PatchIat(IntPtr moduleBase, string targetFunc, IntPtr replacement)
    {
        byte* b = (byte*)moduleBase;
        if (b[0] != 'M' || b[1] != 'Z') return 0;
        int pe = *(int*)(b + 0x3C);
        int importRva = *(int*)(b + pe + 24 + 120);
        if (importRva == 0) return 0;

        int count = 0;
        for (byte* desc = b + importRva; ; desc += 20)
        {
            int iltRva = *(int*)(desc + 0);
            int nameRva = *(int*)(desc + 12);
            int iatRva = *(int*)(desc + 16);
            if (nameRva == 0 || iltRva == 0 || iatRva == 0) break;

            ulong* ilt = (ulong*)(b + iltRva);
            IntPtr* iat = (IntPtr*)(b + iatRva);
            for (int i = 0; ilt[i] != 0; i++)
            {
                if ((ilt[i] & 0x8000000000000000UL) != 0) continue;
                string fn = Marshal.PtrToStringAnsi((IntPtr)(b + (int)ilt[i] + 2)) ?? "";
                if (fn == targetFunc && VirtualProtect((IntPtr)(&iat[i]), (nuint)IntPtr.Size, PageReadWrite, out uint oldProt))
                {
                    iat[i] = replacement;
                    VirtualProtect((IntPtr)(&iat[i]), (nuint)IntPtr.Size, oldProt, out _);
                    count++;
                }
            }
        }
        return count;
    }

    private static string AddDynamicDep(string family, ulong minVer, int rank)
    {
        int hr = TryCreatePackageDependency(IntPtr.Zero, family, minVer, ArchX64, LifetimeProcess, null, 0, out IntPtr id);
        if (hr != 0) Marshal.ThrowExceptionForHR(hr);
        hr = AddPackageDependency(id, rank, 0, out _, out IntPtr fullPtr);
        if (hr != 0) Marshal.ThrowExceptionForHR(hr);
        return fullPtr != IntPtr.Zero ? Marshal.PtrToStringUni(fullPtr) ?? family : family;
    }

    private static string? GetArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }
}
