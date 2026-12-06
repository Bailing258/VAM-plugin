using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using DynamicCSharp.Compiler;
using HarmonyLib;

public partial class AllPackagesLinkerBepInEx {
    private const string ScriptCacheHarmonyId = "local.vam.allpackageslinker.script-compile-cache";
    private const int ScriptCacheMagic = 0x31435041;
    private const int MaxCompiledScriptBytes = 32 * 1024 * 1024;
    private bool scriptCompileCacheEnabled = true;
    private Harmony scriptCacheHarmony;
    private static AllPackagesLinkerBepInEx scriptCacheOwner;
    private static FieldInfo scriptBackendParameters, scriptBackendAssembly, scriptBackendSymbols, scriptBackendDebug;
    private static Type scriptCompilerErrorType;
    private static readonly Dictionary<string, string> scriptReferenceFingerprints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private static readonly object scriptReferenceLock = new object();

    private sealed class ScriptCompileCacheState {
        public string key, path;
        public string[] sources;
        public bool hit;
    }

    private void InstallScriptCompileCache() {
        scriptCacheOwner = this;
        try {
            Type backend = typeof(ScriptCompiler).Assembly.GetType("DynamicCSharp.Compiler.McsMarshal", true);
            scriptCompilerErrorType = backend.Assembly.GetType("DynamicCSharp.Compiler.ScriptCompilerError", true);
            BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            scriptBackendParameters = backend.GetField("parameters", flags);
            scriptBackendAssembly = backend.GetField("assemblyData", flags);
            scriptBackendSymbols = backend.GetField("symbolsData", flags);
            scriptBackendDebug = backend.GetField("generateSymbols", flags);
            if (object.ReferenceEquals(scriptBackendParameters, null) || object.ReferenceEquals(scriptBackendAssembly, null)
                || object.ReferenceEquals(scriptBackendSymbols, null) || object.ReferenceEquals(scriptBackendDebug, null))
                throw new MissingFieldException("McsMarshal compiler layout changed");
            scriptCacheHarmony = new Harmony(ScriptCacheHarmonyId);
            scriptCacheHarmony.Patch(AccessTools.Method(backend, "CompileFiles", new Type[] { typeof(string[]) }),
                new HarmonyMethod(AccessTools.Method(typeof(AllPackagesLinkerBepInEx), "ScriptCompileCachePrefix")),
                new HarmonyMethod(AccessTools.Method(typeof(AllPackagesLinkerBepInEx), "ScriptCompileCachePostfix")));
            DebugLog("Script compilation cache installed. enabled=" + scriptCompileCacheEnabled);
        } catch (Exception error) {
            if (scriptCacheHarmony != null) scriptCacheHarmony.UnpatchAll(ScriptCacheHarmonyId);
            scriptCacheHarmony = null;
            DebugLog("Script compilation cache unavailable: " + error.Message);
        }
    }

    private void UninstallScriptCompileCache() {
        if (scriptCacheHarmony != null) scriptCacheHarmony.UnpatchAll(ScriptCacheHarmonyId);
        scriptCacheHarmony = null;
        if (object.ReferenceEquals(scriptCacheOwner, this)) scriptCacheOwner = null;
        Monitor.Enter(scriptReferenceLock);
        try { scriptReferenceFingerprints.Clear(); } finally { Monitor.Exit(scriptReferenceLock); }
    }

    private static bool ScriptCompileCachePrefix(object __instance, string[] __0, ref object __result, ref ScriptCompileCacheState __state) {
        __state = null;
        AllPackagesLinkerBepInEx owner = scriptCacheOwner;
        if (owner == null || !owner.scriptCompileCacheEnabled || Environment.GetEnvironmentVariable("APL_SCRIPT_CACHE_DISABLE") == "1") return true;
        try {
            // CompileFiles runs under ScriptCompiler.compilerLock. Hooking this
            // backend keeps ResetCompiler, warnings, IsCompiling, security checks,
            // AppDomain.Load and all plugin initialization in VaM's original path.
            bool debugSymbols = (bool)scriptBackendDebug.GetValue(__instance);
            // MDB remapping has not been validated on VaM's legacy Mono.
            // Debug compilations keep the native compiler path.
            if (debugSymbols) return true;
            CompilerParameters parameters = (CompilerParameters)scriptBackendParameters.GetValue(__instance);
            string key = BuildScriptCompileCacheKey(parameters, __0);
            if (key == null) return true;
            key += "-release";
            ScriptCompileCacheState state = new ScriptCompileCacheState();
            state.key = key;
            state.path = Path.Combine(Path.Combine(owner.dataRoot, "script-compile-cache"), ScriptCacheSha256(Encoding.UTF8.GetBytes(key)) + ".aplcache");
            state.sources = (string[])__0.Clone();
            __state = state;
            byte[] payload = ReadCompiledScriptCache(state.path, key);
            if (payload == null) return true;
            byte[] data, symbols;
            DecodeCompiledScript(payload, out data, out symbols);
            if (symbols != null) return true;
            // Unity's old Mono unifies byte-identical assemblies. Give every
            // cache hit a new assembly identity, as a fresh MCS compile does.
            data = ReidentifyCompiledScript(data);
            scriptBackendAssembly.SetValue(__instance, data);
            scriptBackendSymbols.SetValue(__instance, symbols);
            __result = Array.CreateInstance(scriptCompilerErrorType, 0);
            state.hit = true;
            // CompileShared clears this list after every invocation.
            parameters.ReferencedAssemblies.Clear();
            owner.DebugLog("[ScriptCompileCache] hit key=" + key + ", files=" + __0.Length + ", bytes=" + data.Length);
            return false;
        } catch (Exception error) {
            __state = null;
            owner.DebugLog("[ScriptCompileCache] read fallback: " + error.Message);
            return true;
        }
    }

    private static void ScriptCompileCachePostfix(object __instance, object __result, ScriptCompileCacheState __state) {
        Array errors = __result as Array;
        if (__state == null || __state.hit || errors == null || errors.Length != 0) return;
        try {
            byte[] data = (byte[])scriptBackendAssembly.GetValue(__instance);
            if (data == null || data.Length == 0 || data.Length > MaxCompiledScriptBytes) return;
            // A source edited while MCS is compiling must never poison the key.
            // Reference/config snapshot is kept in the key; source digest is
            // independently checked against the prefix snapshot below.
            string currentSources = ScriptSourcesFingerprint(__state.sources);
            if (!string.Equals(currentSources, __state.key.Split('-')[0], StringComparison.Ordinal)) return;
            byte[] symbols = (byte[])scriptBackendSymbols.GetValue(__instance);
            if (symbols != null && symbols.Length != 0) return;
            byte[] payload = EncodeCompiledScript(data, symbols);
            if (payload.Length > MaxCompiledScriptBytes) return;
            WriteCompiledScriptCache(__state.path, __state.key, payload);
            if (scriptCacheOwner != null) scriptCacheOwner.DebugLog("[ScriptCompileCache] stored key=" + __state.key + ", files=" + __state.sources.Length + ", bytes=" + data.Length);
        } catch (Exception error) {
            if (scriptCacheOwner != null) scriptCacheOwner.DebugLog("[ScriptCompileCache] write skipped: " + error.Message);
        }
    }

    private static string BuildScriptCompileCacheKey(CompilerParameters parameters, string[] sources) {
        if (parameters == null || sources == null || sources.Length == 0
            || parameters.GenerateExecutable || parameters.EmbeddedResources.Count != 0 || parameters.LinkedResources.Count != 0
            || !string.IsNullOrEmpty(parameters.Win32Resource)) return null;
        string sourceHash = ScriptSourcesFingerprint(sources);
        if (sourceHash == null) return null;
        StringBuilder key = new StringBuilder("apl-script-cache-v2\n");
        key.Append(Environment.Version).Append('\n');
        key.Append(parameters.CompilerOptions).Append('\n').Append(parameters.OutputAssembly).Append('\n');
        key.Append(parameters.GenerateInMemory).Append('|').Append(parameters.IncludeDebugInformation).Append('|').Append(parameters.WarningLevel).Append('|').Append(parameters.TreatWarningsAsErrors).Append('\n');
        key.Append(ScriptReferenceFingerprint(typeof(ScriptCompiler).Assembly.Location)).Append('\n');
        string compilerPath = Path.Combine(Path.GetDirectoryName(typeof(ScriptCompiler).Assembly.Location), "mcs.dll");
        if (!File.Exists(compilerPath)) return null;
        key.Append(ScriptReferenceFingerprint(compilerPath)).Append('\n');
        key.Append(ScriptReferenceFingerprint(typeof(object).Assembly.Location)).Append('\n');
        foreach (string reference in parameters.ReferencedAssemblies) {
            string path = ResolveScriptReferencePath(reference);
            if (path == null) return null;
            key.Append(reference).Append('|').Append(ScriptReferenceFingerprint(path)).Append('\n');
        }
        return sourceHash + "-" + ScriptCacheSha256(Encoding.UTF8.GetBytes(key.ToString()));
    }

    private static string ScriptSourcesFingerprint(string[] sources) {
        if (sources == null || sources.Length == 0) return null;
        using (MemoryStream combined = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(combined)) {
            foreach (string source in sources) {
                if (string.IsNullOrEmpty(source)) return null;
                string full = Path.GetFullPath(source);
                if (!File.Exists(full) || !full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return null;
                FileInfo file = new FileInfo(full);
                if (file.Length > 16 * 1024 * 1024) return null;
                writer.Write(full); writer.Write(ScriptCacheSha256(File.ReadAllBytes(full)));
            }
            writer.Flush();
            return ScriptCacheSha256(combined.ToArray());
        }
    }

    private static string ResolveScriptReferencePath(string reference) {
        if (string.IsNullOrEmpty(reference)) return null;
        if (File.Exists(reference)) return Path.GetFullPath(reference);
        string managed = Path.GetDirectoryName(typeof(ScriptCompiler).Assembly.Location);
        string candidate = Path.Combine(managed, reference);
        if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies()) {
            try {
                if (string.Equals(assembly.GetName().Name + ".dll", reference, StringComparison.OrdinalIgnoreCase) && File.Exists(assembly.Location))
                    return assembly.Location;
            } catch {}
        }
        return null;
    }

    private static string ScriptReferenceFingerprint(string path) {
        FileInfo file = new FileInfo(path);
        string stamp = file.FullName + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks;
        Monitor.Enter(scriptReferenceLock);
        try {
            string hash;
            if (scriptReferenceFingerprints.TryGetValue(stamp, out hash)) return hash;
            hash = ScriptCacheSha256(File.ReadAllBytes(path));
            scriptReferenceFingerprints[stamp] = hash;
            return hash;
        } finally { Monitor.Exit(scriptReferenceLock); }
    }

    private static byte[] ReidentifyCompiledScript(byte[] data) {
        using (MemoryStream input = new MemoryStream(data))
        using (Mono.Cecil.AssemblyDefinition assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(input))
        using (MemoryStream output = new MemoryStream()) {
            assembly.Name.Name += "_apl_" + Guid.NewGuid().ToString("N");
            // Keep the original module identity and implementation. Only the
            // assembly name changes; debug compilations bypass this cache.
            assembly.Write(output);
            return output.ToArray();
        }
    }

    private static byte[] EncodeCompiledScript(byte[] data, byte[] symbols) {
        using (MemoryStream output = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(output)) {
            writer.Write(data.Length); writer.Write(data);
            writer.Write(symbols == null ? 0 : symbols.Length);
            if (symbols != null) writer.Write(symbols);
            writer.Flush(); return output.ToArray();
        }
    }

    private static void DecodeCompiledScript(byte[] payload, out byte[] data, out byte[] symbols) {
        using (BinaryReader reader = new BinaryReader(new MemoryStream(payload))) {
            int size = reader.ReadInt32();
            if (size <= 0 || size > MaxCompiledScriptBytes) throw new InvalidDataException("Invalid assembly size");
            data = reader.ReadBytes(size);
            int symbolSize = reader.ReadInt32();
            if (symbolSize < 0 || symbolSize > MaxCompiledScriptBytes || reader.BaseStream.Length - reader.BaseStream.Position != symbolSize || data.Length != size)
                throw new InvalidDataException("Invalid compiled script payload");
            symbols = symbolSize == 0 ? null : reader.ReadBytes(symbolSize);
        }
    }

    private static string ScriptCacheSha256(byte[] bytes) {
        using (SHA256 hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    private static byte[] ReadCompiledScriptCache(string path, string key) {
        if (!File.Exists(path)) return null;
        FileInfo file = new FileInfo(path);
        if (file.Length < 100 || file.Length > MaxCompiledScriptBytes + 4096) return null;
        using (BinaryReader reader = new BinaryReader(File.OpenRead(path))) {
            if (reader.ReadInt32() != ScriptCacheMagic || reader.ReadString() != key) return null;
            string hash = reader.ReadString();
            int count = reader.ReadInt32();
            if (count <= 0 || count > MaxCompiledScriptBytes || reader.BaseStream.Length - reader.BaseStream.Position != count) return null;
            byte[] data = reader.ReadBytes(count);
            return data.Length == count && ScriptCacheSha256(data) == hash ? data : null;
        }
    }

    private static void WriteCompiledScriptCache(string path, string key, byte[] data) {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using (BinaryWriter writer = new BinaryWriter(File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))) {
                writer.Write(ScriptCacheMagic); writer.Write(key); writer.Write(ScriptCacheSha256(data)); writer.Write(data.Length); writer.Write(data);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
