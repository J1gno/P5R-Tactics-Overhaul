using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Reloaded.Memory.SigScan.ReloadedII.Interfaces;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Internal;
using TacticsOverhaul.DebugLogger.Configuration;

namespace TacticsOverhaul.DebugLogger;

public sealed unsafe class Mod : IMod
{
    private const string CommTableSignature = "4C 8D 3D ?? ?? ?? ?? 8B F5";
    private const int DbgPutIndex = 0x6B;
    private const uint PageReadWrite = 0x04;
    private const int ScriptCtxPcOffset = 0x28;
    private const int ScriptCtxSpOffset = 0x2C;
    private const int ScriptCtxTypesOffset = 0x30;
    private const int ScriptCtxValuesOffset = 0x60;
    private const int ScriptCtxHeaderOffset = 0x1E0;
    private const int ScriptCtxCodeOffset = 0x200;
    private const int ScriptCtxMaxStack = 48;

    private static Mod? s_instance;
    private static nint s_mainModuleBase;
    private static nint s_currentScriptCtxPtrAddr;
    private static volatile bool s_loggingEnabled;
    private static volatile bool s_logToFile;
    private static string s_logFilePath = string.Empty;
    private static int s_dbgPutCalls;
    private static int s_lastDbgPutArg;
    private static int s_crashLogCount;
    private static readonly object s_vehLock = new();
    private static nint s_vehHandle;

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct CommSection
    {
        public CommEntry* Entries;
        public ulong Count;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct CommEntry
    {
        public IntPtr FnPtr;
        public ulong ArgCount;
        public IntPtr Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionRecord
    {
        public uint ExceptionCode;
        public uint ExceptionFlags;
        public nint ExceptionRecordPtr;
        public nint ExceptionAddress;
        public uint NumberParameters;
        public nint Info0;
        public nint Info1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionPointers
    {
        public ExceptionRecord* ExceptionRecord;
        public nint ContextRecord;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll")]
    private static extern nint AddVectoredExceptionHandler(uint first, delegate* unmanaged[Stdcall]<ExceptionPointers*, int> handler);

    [DllImport("kernel32.dll")]
    private static extern uint RemoveVectoredExceptionHandler(nint handle);

    private IModLoader? _modLoader;
    private ILogger? _logger;
    private Config _config = new();
    private string _modDir = string.Empty;
    private string _logFilePath = string.Empty;

    private readonly TurnDecoder _decoder = new();
    private readonly ConcurrentQueue<string> _fileQueue = new();
    private readonly AutoResetEvent _fileSignal = new(false);
    private readonly object _writerInitLock = new();
    private bool _writerStarted;
    private bool _wroteSessionHeader;

    private int _errorCount;

    private IntPtr* _patchedFnSlot;
    private IntPtr _originalFnPtr;

    public void StartEx(IModLoaderV1 loader, IModConfigV1 modConfig)
    {
        _modLoader = (IModLoader)loader;
        _logger = (ILogger)_modLoader.GetLogger();
        _modDir = _modLoader.GetDirectoryForModId(modConfig.ModId);
        _logFilePath = Path.Combine(_modDir, "TacticsOverhaul_Debug.log");
        s_logFilePath = _logFilePath;

        string configDir = _modLoader.GetModConfigDirectory(modConfig.ModId);
        var configurator = new Configurator(configDir);
        configurator.SetModDirectory(_modDir);
        _config = configurator.GetConfig();
        s_loggingEnabled = _config.EnableDebugLogging;
        s_logToFile = _config.LogToFile;
        _config.ConfigurationUpdated += OnConfigUpdated;

        if (!_modLoader.GetController<IStartupScanner>().TryGetTarget(out var startupScanner) || startupScanner == null)
        {
            _logger.WriteLine("[TacticsOverhaul] Warning: Reloaded.Memory.SigScan.ReloadedII not found; Debug Logger hook disabled.", Color.Orange);
            return;
        }

        nint baseAddress = Process.GetCurrentProcess().MainModule!.BaseAddress;
        s_mainModuleBase = baseAddress;
        if (_config.EnableDebugLogging)
            EnsureCrashHandlerInstalled();
        startupScanner.AddMainModuleScan(CommTableSignature, result =>
        {
            if (!result.Found)
            {
                _logger.WriteLine("[TacticsOverhaul] Warning: P5R FlowScript COMM table signature not found; Debug Logger hook disabled.", Color.Orange);
                return;
            }

            InstallCommHook(baseAddress + result.Offset);
        });
    }

    public void Start(IModLoaderV1 loader)
    {
        // Reloaded-II calls StartEx for IModV2 implementations.
    }

    private void InstallCommHook(nint scanAddr)
    {
        try
        {
            // 4C 8D 3D [disp32] -> lea r15, [rip + disp32]
            int disp = *(int*)(scanAddr + 3);
            nint sectionTableAddr = scanAddr + 7 + disp;

            CommSection* sections = (CommSection*)sectionTableAddr;
            CommSection commonSec = sections[0];

            if (commonSec.Entries == null || commonSec.Count <= DbgPutIndex)
            {
                _logger?.WriteLine("[TacticsOverhaul] Warning: Invalid Common COMM table layout; Debug Logger hook skipped.", Color.Orange);
                return;
            }

            CommEntry* dbgPutEntry = &commonSec.Entries[DbgPutIndex];
            if (dbgPutEntry->ArgCount != 1)
            {
                _logger?.WriteLine($"[TacticsOverhaul] Warning: Unexpected DBG_PUT argCount={dbgPutEntry->ArgCount}; Debug Logger hook skipped.", Color.Orange);
                return;
            }

            // +25: 48 89 1D [disp32] -> mov [gCurrentScriptContext], rbx
            if (*(byte*)(scanAddr + 25) != 0x48 || *(byte*)(scanAddr + 26) != 0x89 || *(byte*)(scanAddr + 27) != 0x1D)
            {
                _logger?.WriteLine("[TacticsOverhaul] Warning: Could not verify ScriptContext global in COMM dispatcher; Debug Logger hook skipped.", Color.Orange);
                return;
            }

            int ctxDisp = *(int*)(scanAddr + 28);
            nint scriptCtxPtrAddr = scanAddr + 32 + ctxDisp;

            s_instance = this;
            s_currentScriptCtxPtrAddr = scriptCtxPtrAddr;
            s_loggingEnabled = _config.EnableDebugLogging;

            delegate* unmanaged[Cdecl]<int> hookPtr = &OnDbgPutNative;
            IntPtr newFnPtr = (IntPtr)hookPtr;

            IntPtr* slot = &dbgPutEntry->FnPtr;
            if (!VirtualProtect((IntPtr)slot, (UIntPtr)IntPtr.Size, PageReadWrite, out uint oldProtect))
            {
                _logger?.WriteLine("[TacticsOverhaul] Warning: VirtualProtect failed while installing Debug Logger hook.", Color.Orange);
                return;
            }

            _originalFnPtr = *slot;
            *slot = newFnPtr;
            _patchedFnSlot = slot;
            VirtualProtect((IntPtr)slot, (UIntPtr)IntPtr.Size, oldProtect, out _);

            if (_config.EnableDebugLogging)
            {
                AnnounceEnabled();
            }
        }
        catch (Exception ex)
        {
            _logger?.WriteLine($"[TacticsOverhaul] Warning: Failed to install Debug Logger hook: {ex.Message}", Color.Orange);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnDbgPutNative()
    {
        // Fast path when logging is disabled: single volatile read (~1 ns, zero allocations, zero native calls)
        if (!s_loggingEnabled || s_currentScriptCtxPtrAddr == 0)
            return 1;

        try
        {
            // Read arg0 directly from P5R's FlowScript VM stack (avoids calling Denuvo-virtualized GetIntArg)
            nint ctx = *(nint*)s_currentScriptCtxPtrAddr;
            if (ctx == 0)
                return 1;

            int sp = *(int*)(ctx + ScriptCtxSpOffset);
            if (sp < 1 || sp > ScriptCtxMaxStack)
                return 1;

            int topIdx = sp - 1;
            byte topType = *(byte*)(ctx + ScriptCtxTypesOffset + topIdx);
            if (topType != 0)
                return 1;

            int arg = *(int*)(ctx + ScriptCtxValuesOffset + (topIdx * 8));
            Interlocked.Increment(ref s_dbgPutCalls);
            s_lastDbgPutArg = arg;
            s_instance?.HandleDbgPut(arg);
        }
        catch
        {
            // Never allow an exception to cross the unmanaged boundary.
        }

        return 1;
    }

    private static bool IsValidUserPtr(nint ptr) => (nuint)ptr >= 0x10000u && (nuint)ptr < 0x00007FFFFFFFFFFFu;

    private static void EnsureCrashHandlerInstalled()
    {
        lock (s_vehLock)
        {
            if (s_vehHandle != 0)
                return;

            // first=0 installs after CLR/SEH handlers so handled CLR/Denuvo exceptions are not logged as crashes.
            delegate* unmanaged[Stdcall]<ExceptionPointers*, int> handler = &OnVectoredException;
            s_vehHandle = AddVectoredExceptionHandler(0, handler);
        }
    }

    private static void RemoveCrashHandler()
    {
        lock (s_vehLock)
        {
            nint handle = s_vehHandle;
            s_vehHandle = 0;
            if (handle != 0)
            {
                RemoveVectoredExceptionHandler(handle);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int OnVectoredException(ExceptionPointers* ep)
    {
        if (!s_loggingEnabled || ep == null || ep->ExceptionRecord == null)
            return 0;

        uint code = ep->ExceptionRecord->ExceptionCode;
        // Only log fatal native crashes (exclude 0xC00000FD stack overflow to avoid guard-page double-fault).
        if (code != 0xC0000005u && code != 0xC0000094u &&
            code != 0xC000001Du && code != 0xC0000409u && code != 0xC0000602u && code != 0xC0000096u)
            return 0;

        if (Interlocked.Increment(ref s_crashLogCount) > 8)
            return 0;

        try
        {
            nint rip = ep->ExceptionRecord->ExceptionAddress;
            long rva = rip - s_mainModuleBase;
            nint rwFlag = ep->ExceptionRecord->Info0;
            nint faultAddr = ep->ExceptionRecord->Info1;

            string scriptInfo = "scriptCtx=0";
            if (IsValidUserPtr(s_currentScriptCtxPtrAddr))
            {
                nint ctx = *(nint*)s_currentScriptCtxPtrAddr;
                if (IsValidUserPtr(ctx))
                {
                    int pc = *(int*)(ctx + ScriptCtxPcOffset);
                    int sp = *(int*)(ctx + ScriptCtxSpOffset);
                    nint codePtr = *(nint*)(ctx + ScriptCtxCodeOffset);
                    nint hdrPtr = *(nint*)(ctx + ScriptCtxHeaderOffset);
                    string insnStr = "";
                    if (IsValidUserPtr(codePtr) && pc >= 0 && pc < 65536)
                    {
                        ushort rawOp = *(ushort*)(codePtr + (pc * 4));
                        ushort rawOper = *(ushort*)(codePtr + (pc * 4) + 2);
                        bool be = IsValidUserPtr(hdrPtr) && ((*(byte*)(hdrPtr + 0x18)) & 1) != 0;
                        ushort op = be ? BinaryPrimitives.ReverseEndianness(rawOp) : rawOp;
                        ushort oper = be ? BinaryPrimitives.ReverseEndianness(rawOper) : rawOper;
                        insnStr = $" op={op} oper=0x{oper:X4}";
                    }
                    scriptInfo = $"scriptCtx=0x{ctx:X} pc={pc} sp={sp}{insnStr}";
                }
            }

            string line = $"[TacticsOverhaul] CRASH! code=0x{code:X8} rip=0x{rip:X} (P5R+0x{rva:X}) rw={rwFlag} addr=0x{faultAddr:X} | {scriptInfo} | dbgPutCalls={s_dbgPutCalls} lastArg={s_lastDbgPutArg}";
            if (s_logToFile && !string.IsNullOrEmpty(s_logFilePath))
            {
                using var stream = new FileStream(s_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream);
                writer.WriteLine(line);
            }
            s_instance?._logger?.WriteLine(line, Color.OrangeRed);
        }
        catch
        {
            // Never interfere with exception dispatch.
        }

        return 0; // EXCEPTION_CONTINUE_SEARCH
    }

    private void HandleDbgPut(int arg)
    {
        // Silently ignore DBG_PUT calls that are not part of Tactics Overhaul's turn log protocol.
        if (arg < 100_000_000 || arg >= 400_000_000)
            return;

        try
        {
            string? line = _decoder.Feed(arg);
            if (line != null)
            {
                _logger?.WriteLineAsync(line, Color.LightSkyBlue);
                if (s_logToFile)
                {
                    EnqueueFileLine(line);
                }
            }
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _errorCount) <= 10)
            {
                string err = $"[TacticsOverhaul] Error in HandleDbgPut: {ex.GetType().Name}: {ex.Message}";
                _logger?.WriteLineAsync(err, Color.OrangeRed);
                if (s_logToFile)
                    EnqueueFileLine(err);
            }
        }
    }

    private void OnConfigUpdated(IUpdatableConfigurable updated)
    {
        if (updated is Config cfg)
        {
            _config = cfg;
            s_loggingEnabled = _config.EnableDebugLogging;
            s_logToFile = _config.LogToFile;
            if (_config.EnableDebugLogging)
            {
                EnsureCrashHandlerInstalled();
                AnnounceEnabled();
            }
            else
            {
                RemoveCrashHandler();
                _logger?.WriteLineAsync("[TacticsOverhaul] Debug logging DISABLED.", Color.Gray);
            }
        }
    }

    private void AnnounceEnabled()
    {
        string fileHint = _config.LogToFile ? $" (file: {_logFilePath})" : " (console only)";
        string msg = $"[TacticsOverhaul] Debug logging ENABLED{fileHint}";
        _logger?.WriteLineAsync(msg, Color.LimeGreen);
        if (_config.LogToFile)
        {
            EnqueueFileLine(msg);
        }
    }

    private void EnsureWriterThreadStarted()
    {
        if (_writerStarted)
            return;

        lock (_writerInitLock)
        {
            if (_writerStarted)
                return;
            _writerStarted = true;

            var thread = new Thread(FileWriterLoop)
            {
                Name = "TacticsOverhaul.LogWriter",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            thread.Start();
        }
    }

    private void EnqueueFileLine(string line)
    {
        EnsureWriterThreadStarted();
        _fileQueue.Enqueue(line);
        _fileSignal.Set();
    }

    private void FileWriterLoop()
    {
        while (true)
        {
            _fileSignal.WaitOne();
            try
            {
                using var stream = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream);

                if (!_wroteSessionHeader)
                {
                    _wroteSessionHeader = true;
                    if (stream.Length > 0)
                        writer.WriteLine();
                    writer.WriteLine($"=== Tactics Overhaul Debug Log Session ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
                }

                while (_fileQueue.TryPeek(out string? line))
                {
                    writer.WriteLine(line);
                    _fileQueue.TryDequeue(out _);
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref _errorCount) <= 10)
                {
                    _logger?.WriteLineAsync($"[TacticsOverhaul] Warning: Failed writing log file '{_logFilePath}': {ex.Message}", Color.Orange);
                }
            }
        }
    }

    public void Suspend()
    {
    }

    public void Resume()
    {
    }

    public void Unload()
    {
        RemoveCrashHandler();
        _config.Dispose();
        if (_patchedFnSlot != null && _originalFnPtr != IntPtr.Zero)
        {
            if (VirtualProtect((IntPtr)_patchedFnSlot, (UIntPtr)IntPtr.Size, PageReadWrite, out uint oldProtect))
            {
                *_patchedFnSlot = _originalFnPtr;
                VirtualProtect((IntPtr)_patchedFnSlot, (UIntPtr)IntPtr.Size, oldProtect, out _);
            }
            _patchedFnSlot = null;
        }
    }

    public bool CanUnload() => false;

    public bool CanSuspend() => false;

    public Action Disposing => () => { };
}
