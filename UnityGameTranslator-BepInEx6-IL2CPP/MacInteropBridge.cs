using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using HarmonyLib;
using Iced.Intel;
using Il2CppInterop.Common.XrefScans;

namespace UnityGameTranslator.BepInEx6IL2CPP
{
    /// <summary>
    /// What Il2CppInterop 1.5.3 (the version BepInEx 6 ships) gets wrong on macOS, set right before it is used.
    ///
    /// Three things, each of which ends the game at start-up:
    /// - .NET lists only the main executable in Process.Modules on macOS (Il2CppInterop issue #206), so the game library
    ///   is not found;
    /// - two engine functions are located by reading machine code laid out the way the Windows compiler lays it out;
    ///   the macOS compiler (clang) lays it out differently and the wrong function gets hooked.
    ///
    /// 🔴 It turns itself off. Each piece first reads Il2CppInterop's own answer and acts only when that answer is
    /// missing or differs from the function clang's layout points to. A runtime that lists the library, or an
    /// Il2CppInterop that finds the right functions, leaves it with nothing to do and nothing logged. It is to be
    /// removed once a BepInEx release ships an Il2CppInterop that needs none of it (see analyse/manager-macos.md).
    ///
    /// ⚠ Applied first in Load: Il2CppInterop reads the module list and locates its hooks the first time a type is
    /// registered, which is during this plugin's own start-up. A plugin loaded before this one that registers a type
    /// would reach that point first, and the game would still end.
    /// </summary>
    internal static class MacInteropBridge
    {
        private static ManualLogSource log;
        private static GameLibrary library;

        public static void Apply(Harmony harmony, ManualLogSource logger)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return;

            log = logger;
            library = GameLibrary.Find();
            if (library == null)
            {
                log.LogWarning("[MacBridge] GameAssembly is not loaded in this process: nothing to bridge");
                return;
            }

            harmony.Patch(AccessTools.PropertyGetter(typeof(Process), nameof(Process.Modules)),
                postfix: new HarmonyMethod(typeof(MacInteropBridge), nameof(ModulesPostfix)));

            PatchFinder(harmony, "Il2CppInterop.Runtime.Injection.Hooks.GenericMethod_GetMethod_Hook", nameof(GetMethodPostfix));
            PatchFinder(harmony, "Il2CppInterop.Runtime.Injection.Hooks.MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook", nameof(GetTypeInfoPostfix));
        }

        private static void PatchFinder(Harmony harmony, string hookType, string postfix)
        {
            // An Il2CppInterop that renamed its hooks has been rewritten since: there is nothing left to correct.
            var finder = AccessTools.TypeByName(hookType) is { } type ? AccessTools.Method(type, "FindTargetMethod") : null;
            if (finder == null) return;
            harmony.Patch(finder, postfix: new HarmonyMethod(typeof(MacInteropBridge), postfix));
        }

        // ── The module list ─────────────────────────────────────────────────────────────────────────

        private static bool moduleAdded;

        private static void ModulesPostfix(ref ProcessModuleCollection __result)
        {
            var modules = __result.Cast<ProcessModule>().ToArray();
            if (modules.Any(m => GameLibrary.IsGameAssembly(m.ModuleName))) return;

            var module = library.AsProcessModule();
            if (module == null) return;

            __result = new ProcessModuleCollection(modules.Append(module).ToArray());
            if (moduleAdded) return;
            moduleAdded = true;
            log.LogInfo($"[MacBridge] .NET does not list {module.ModuleName} among this process's modules on macOS: added from dyld (0x{module.BaseAddress.ToInt64():X}, {module.ModuleMemorySize} bytes)");
        }

        // ── GenericMethod::GetMethod ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Il2CppInterop reaches it through Object::GetVirtualMethod and the three-argument shim that calls it, then takes
        /// the shim's second call. clang returns right after the shim's first call and places the real call, the one
        /// whose second argument is the constant 1 (copyMethodPtr = true), after that return.
        /// </summary>
        private static void GetMethodPostfix(ref IntPtr __result)
        {
            var getVirtualMethod = XrefScannerLowLevel.JumpTargets(library.Export("il2cpp_object_get_virtual_method")).FirstOrDefault();
            if (getVirtualMethod == IntPtr.Zero) return;
            var shim = XrefScannerLowLevel.JumpTargets(getVirtualMethod).LastOrDefault();
            if (shim == IntPtr.Zero) return;

            // Only the shim path is in question: an answer found by signature or another path is left as it is.
            if (__result != XrefScannerLowLevel.JumpTargets(shim).Take(2).LastOrDefault()) return;

            var called = Machine.CallWithSecondArgumentOne(shim);
            Correct("GenericMethod::GetMethod", ref __result, called);
        }

        // ── MetadataCache::GetTypeInfoFromTypeDefinitionIndex ───────────────────────────────────────

        /// <summary>
        /// Il2CppInterop takes the first function Image::GetType calls and walks its single-jump thunks. clang makes
        /// Image::GetType call GetAssemblyTypeHandle, then hand over by a tail jump to GetTypeInfoFromHandle, which
        /// turns the handle into an index and tail-jumps to the function wanted — with forwarding stubs in between.
        /// Taking the handle getter instead hooks a function that receives a pointer as if it were an int index.
        /// </summary>
        private static void GetTypeInfoPostfix(ref IntPtr __result)
        {
            var imageGetType = XrefScannerLowLevel.JumpTargets(library.Export("il2cpp_image_get_class")).FirstOrDefault();
            if (imageGetType == IntPtr.Zero) return;

            var fromHandle = Machine.FollowStubs(Machine.TailCallTarget(imageGetType));
            var fromIndex = fromHandle == IntPtr.Zero ? IntPtr.Zero : Machine.FollowStubs(Machine.TailCallTarget(fromHandle));

            // The function wanted takes the index and first checks it against kTypeIndexInvalid (-1): a candidate that
            // does not open that way is not it, and Il2CppInterop's answer stands.
            if (!Machine.OpensByComparingFirstArgumentWithMinusOne(fromIndex)) return;
            Correct("MetadataCache::GetTypeInfoFromTypeDefinitionIndex", ref __result, fromIndex);
        }

        private static void Correct(string function, ref IntPtr found, IntPtr clangAnswer)
        {
            if (clangAnswer == IntPtr.Zero || clangAnswer == found) return;
            log.LogInfo($"[MacBridge] {function}: Il2CppInterop found 0x{found.ToInt64():X}, the macOS layout points to 0x{clangAnswer.ToInt64():X} — hooking the latter");
            found = clangAnswer;
        }

        // ── Reading machine code (x86-64, the slice the game runs) ──────────────────────────────────

        private static class Machine
        {
            private static unsafe Decoder At(IntPtr code, int length)
            {
                var decoder = Decoder.Create(64, new StreamCodeReader(new UnmanagedMemoryStream((byte*)code, length, length, FileAccess.Read)));
                decoder.IP = (ulong)code.ToInt64();
                return decoder;
            }

            private static bool IsDirectBranch(in Instruction instruction) =>
                instruction.Op0Kind is OpKind.NearBranch32 or OpKind.NearBranch64;

            /// <summary>The first direct call whose second argument (System V: esi) was just set to 1, read across returns.</summary>
            public static IntPtr CallWithSecondArgumentOne(IntPtr code)
            {
                var decoder = At(code, 512);
                var previous = default(Instruction);
                while (true)
                {
                    decoder.Decode(out var instruction);
                    if (decoder.LastError == DecoderError.NoMoreBytes || instruction.Mnemonic == Mnemonic.Int3) return IntPtr.Zero;

                    if (instruction.Mnemonic == Mnemonic.Call && IsDirectBranch(instruction)
                        && previous.Mnemonic == Mnemonic.Mov && previous.Op0Kind == OpKind.Register
                        && previous.Op0Register is Register.ESI or Register.RSI or Register.SIL
                        && previous.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 or OpKind.Immediate32to64
                        && previous.GetImmediate(1) == 1)
                        return (IntPtr)(long)instruction.NearBranchTarget;

                    previous = instruction;
                }
            }

            /// <summary>Where a function hands over at its end by an unconditional jump; zero when it returns first.</summary>
            public static IntPtr TailCallTarget(IntPtr code)
            {
                var decoder = At(code, 4096);
                while (true)
                {
                    decoder.Decode(out var instruction);
                    if (decoder.LastError == DecoderError.NoMoreBytes || instruction.Mnemonic == Mnemonic.Int3) return IntPtr.Zero;
                    if (instruction.FlowControl == FlowControl.Return) return IntPtr.Zero;
                    if (instruction.FlowControl == FlowControl.UnconditionalBranch && !instruction.IsJmpShort && IsDirectBranch(instruction))
                        return (IntPtr)(long)instruction.NearBranchTarget;
                }
            }

            /// <summary>Through the stubs that only set up and drop a frame before jumping on (push rbp; mov rbp, rsp; pop rbp; jmp).</summary>
            public static IntPtr FollowStubs(IntPtr code)
            {
                while (code != IntPtr.Zero && IsForwardingStub(code))
                    code = TailCallTarget(code);
                return code;
            }

            private static bool IsForwardingStub(IntPtr code)
            {
                var decoder = At(code, 32);
                while (true)
                {
                    decoder.Decode(out var instruction);
                    if (decoder.LastError == DecoderError.NoMoreBytes) return false;
                    if (instruction.FlowControl == FlowControl.UnconditionalBranch) return true;
                    var frameOnly = instruction.Mnemonic is Mnemonic.Push or Mnemonic.Pop && instruction.Op0Register == Register.RBP
                                    || instruction.Mnemonic == Mnemonic.Mov && instruction.Op0Register == Register.RBP && instruction.Op1Register == Register.RSP;
                    if (!frameOnly) return false;
                }
            }

            /// <summary>Whether the function's first test, past its frame set-up, is cmp edi, -1.</summary>
            public static bool OpensByComparingFirstArgumentWithMinusOne(IntPtr code)
            {
                if (code == IntPtr.Zero) return false;
                var decoder = At(code, 64);
                // The registers it saves come first: push rbp, mov rbp, rsp, then up to six pushes and a stack adjustment.
                for (var read = 0; read < 16; read++)
                {
                    decoder.Decode(out var instruction);
                    if (decoder.LastError == DecoderError.NoMoreBytes) return false;
                    if (instruction.Mnemonic == Mnemonic.Cmp)
                        return instruction.Op0Kind == OpKind.Register && instruction.Op0Register == Register.EDI
                               && instruction.Op1Kind is OpKind.Immediate8to32 or OpKind.Immediate32
                               && unchecked((int)instruction.GetImmediate(1)) == -1;
                    if (instruction.FlowControl != FlowControl.Next) return false;
                }
                return false;
            }
        }

        // ── The game library, as dyld knows it ──────────────────────────────────────────────────────

        private sealed class GameLibrary
        {
            private static readonly string[] Names = { "GameAssembly.dylib" };

            private readonly string path;
            private readonly IntPtr header;
            private readonly long size;
            private IntPtr handle;

            private GameLibrary(string path, IntPtr header, long size)
            {
                this.path = path;
                this.header = header;
                this.size = size;
            }

            public static bool IsGameAssembly(string moduleName) =>
                Names.Any(n => string.Equals(Path.GetFileName(moduleName ?? ""), n, StringComparison.OrdinalIgnoreCase));

            [DllImport("/usr/lib/libSystem.B.dylib")] private static extern uint _dyld_image_count();
            [DllImport("/usr/lib/libSystem.B.dylib")] private static extern IntPtr _dyld_get_image_name(uint index);
            [DllImport("/usr/lib/libSystem.B.dylib")] private static extern IntPtr _dyld_get_image_header(uint index);

            public static GameLibrary Find()
            {
                var count = _dyld_image_count();
                for (uint i = 0; i < count; i++)
                {
                    var name = Marshal.PtrToStringUTF8(_dyld_get_image_name(i));
                    if (name == null || !IsGameAssembly(name)) continue;
                    var header = _dyld_get_image_header(i);
                    return new GameLibrary(name, header, MappedSize(header));
                }
                return null;
            }

            public IntPtr Export(string name)
            {
                if (handle == IntPtr.Zero) handle = NativeLibrary.Load(path);
                return NativeLibrary.TryGetExport(handle, name, out var address) ? address : IntPtr.Zero;
            }

            private const uint MH_MAGIC_64 = 0xfeedfacf;
            private const uint LC_SEGMENT_64 = 0x19;

            /// <summary>From the header (the start of __TEXT) to the end of the last segment; __PAGEZERO left out.</summary>
            private static unsafe long MappedSize(IntPtr header)
            {
                var bytes = (byte*)header;
                if (*(uint*)bytes != MH_MAGIC_64)
                    throw new NotSupportedException($"GameAssembly is not a 64-bit Mach-O image (magic 0x{*(uint*)bytes:X8})");

                var commandCount = *(uint*)(bytes + 16);
                var command = bytes + 32; // sizeof(mach_header_64)
                ulong textStart = ulong.MaxValue, end = 0;
                for (var c = 0; c < commandCount; c++)
                {
                    var kind = *(uint*)command;
                    if (kind == LC_SEGMENT_64)
                    {
                        var segment = new string((sbyte*)(command + 8), 0, 16).TrimEnd('\0');
                        var vmaddr = *(ulong*)(command + 24);
                        var vmsize = *(ulong*)(command + 32);
                        if (segment == "__TEXT") textStart = vmaddr;
                        if (segment != "__PAGEZERO" && vmaddr + vmsize > end) end = vmaddr + vmsize;
                    }
                    command += *(uint*)(command + 4);
                }

                if (textStart == ulong.MaxValue) throw new NotSupportedException("GameAssembly has no __TEXT segment");
                return (long)(end - textStart);
            }

            /// <summary>
            /// A ProcessModule carrying this library. .NET gives the type no public constructor: it is made empty and its
            /// properties set through their non-public setters, then read back — a runtime whose type is built otherwise
            /// gets nothing added rather than a module with wrong values.
            /// </summary>
            public ProcessModule AsProcessModule()
            {
                var module = (ProcessModule)RuntimeHelpers.GetUninitializedObject(typeof(ProcessModule));
                GC.SuppressFinalize(module);
                Set(module, nameof(ProcessModule.ModuleName), Path.GetFileName(path));
                Set(module, nameof(ProcessModule.FileName), path);
                Set(module, nameof(ProcessModule.BaseAddress), header);
                Set(module, nameof(ProcessModule.ModuleMemorySize), (int)Math.Min(size, int.MaxValue));

                if (module.ModuleName == Path.GetFileName(path) && module.BaseAddress == header && module.ModuleMemorySize > 0)
                    return module;

                log.LogWarning("[MacBridge] This .NET builds ProcessModule differently: GameAssembly could not be added to the module list");
                return null;
            }

            private static void Set(ProcessModule module, string property, object value)
            {
                var setter = typeof(ProcessModule).GetProperty(property)?.GetSetMethod(true);
                if (setter != null)
                    setter.Invoke(module, new[] { value });
                else
                    typeof(ProcessModule).GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(module, value);
            }
        }
    }
}
