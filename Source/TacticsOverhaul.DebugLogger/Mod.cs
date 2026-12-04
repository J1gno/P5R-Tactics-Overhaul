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
    private const string PlayerAiLoaderSignature = "48 8D 95 D0 03 00 00 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 63 9D D0 03 00 00 48 8B F8";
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

    private bool _sawFirstPacket;
    private int _unexpectedPacketCount;
    private int _errorCount;

    private IntPtr* _patchedFnSlot;
    private IntPtr _originalFnPtr;
    private IntPtr _installedFnPtr;
    private nint _playerAiBufPtrAddr;
    private bool _ramCheckStarted;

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

        startupScanner.AddMainModuleScan(PlayerAiLoaderSignature, result =>
        {
            if (!result.Found)
                return;

            ResolvePlayerAiBufPtr(baseAddress + result.Offset);
        });
    }

    public void Start(IModLoaderV1 loader)
    {
        // Reloaded-II calls StartEx for IModV2 implementations.
    }

    private void ResolvePlayerAiBufPtr(nint matchAddr)
    {
        try
        {
            // +7: 48 8D 0D [disp32] -> lea rcx, ["battle/script/PlayerAI.bf"]
            int strDisp = *(int*)(matchAddr + 10);
            nint strAddr = matchAddr + 14 + strDisp;
            string? path = Marshal.PtrToStringAnsi(strAddr);
            if (!string.Equals(path, "battle/script/PlayerAI.bf", StringComparison.OrdinalIgnoreCase))
                return;

            // +40: 48 89 05 [disp32] -> mov [gPlayerAiBuf], rax
            if (*(byte*)(matchAddr + 40) == 0x48 && *(byte*)(matchAddr + 41) == 0x89 && *(byte*)(matchAddr + 42) == 0x05)
            {
                int bufDisp = *(int*)(matchAddr + 43);
                _playerAiBufPtrAddr = matchAddr + 47 + bufDisp;
                if (_config.EnableDebugLogging)
                    StartOneShotPlayerAiRamCheck();
            }
        }
        catch
        {
            // Diagnostic pointer resolution is best-effort.
        }
    }

    private void StartOneShotPlayerAiRamCheck()
    {
        if (_ramCheckStarted || _playerAiBufPtrAddr == 0)
            return;
        _ramCheckStarted = true;

        var thread = new Thread(() =>
        {
            // Wait up to 3 minutes (checking once per second, 0% CPU impact) until PlayerAI.bf loads into RAM
            for (int i = 0; i < 180; i++)
            {
                if (!_config.EnableDebugLogging)
                {
                    Thread.Sleep(2000);
                    continue;
                }

                nint buf = *(nint*)_playerAiBufPtrAddr;
                if (buf != 0)
                {
                    try
                    {
                        uint rawSize = *(uint*)(buf + 4);
                        uint rawMagic = *(uint*)(buf + 8);
                        // Header may be big-endian before first Script_Load or little-endian after in-place swap
                        uint fileSize = rawMagic == 0x30574C46u ? BinaryPrimitives.ReverseEndianness(rawSize) : rawSize;
                        bool slotIntact = _patchedFnSlot != null && *_patchedFnSlot == _installedFnPtr;
                        string tag = fileSize == 28128 ? "WARNING: VANILLA PlayerAI.bf LOADED!" : "MOD PlayerAI.bf ACTIVE";
                        string diag = $"[TacticsOverhaul] RAM check: PlayerAI.bf @ 0x{buf:X}, size={fileSize} B ({tag}), hookSlotIntact={slotIntact}";
                        _logger?.WriteLineAsync(diag, fileSize == 28128 ? Color.OrangeRed : Color.LimeGreen);
                        if (_config.LogToFile)
                            EnqueueFileLine(diag);
                    }
                    catch
                    {
                        // Never crash on diagnostic read.
                    }
                    return;
                }

                Thread.Sleep(1000);
            }
        })
        {
            Name = "TacticsOverhaul.RamCheck",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        thread.Start();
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
            _installedFnPtr = newFnPtr;
            _patchedFnSlot = slot;
            VirtualProtect((IntPtr)slot, (UIntPtr)IntPtr.Size, oldProtect, out _);

            if (_config.EnableDebugLogging)
            {
                AnnounceEnabled();
                StartOneShotPlayerAiRamCheck();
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

    private static void EnsureCrashHandlerInstalled()
    {
        if (s_vehHandle != 0)
            return;

        delegate* unmanaged[Stdcall]<ExceptionPointers*, int> handler = &OnVectoredException;
        s_vehHandle = AddVectoredExceptionHandler(1, handler);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int OnVectoredException(ExceptionPointers* ep)
    {
        if (!s_loggingEnabled || ep == null || ep->ExceptionRecord == null)
            return 0;

        uint code = ep->ExceptionRecord->ExceptionCode;
        // Only log fatal native crash exceptions; ignore CLR/C++/debugger/benign exceptions
        if (code != 0xC0000005u && code != 0xC0000094u && code != 0xC00000FDu &&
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
            if (s_currentScriptCtxPtrAddr != 0)
            {
                nint ctx = *(nint*)s_currentScriptCtxPtrAddr;
                if (ctx != 0)
                {
                    int pc = *(int*)(ctx + ScriptCtxPcOffset);
                    int sp = *(int*)(ctx + ScriptCtxSpOffset);
                    nint codePtr = *(nint*)(ctx + ScriptCtxCodeOffset);
                    nint hdrPtr = *(nint*)(ctx + ScriptCtxHeaderOffset);
                    string insnStr = "";
                    if (codePtr != 0 && pc >= 0 && pc < 65536)
                    {
                        ushort rawOp = *(ushort*)(codePtr + (pc * 4));
                        ushort rawOper = *(ushort*)(codePtr + (pc * 4) + 2);
                        bool be = hdrPtr != 0 && ((*(byte*)(hdrPtr + 0x18)) & 1) != 0;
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
                File.AppendAllText(s_logFilePath, line + Environment.NewLine);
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
        try
        {
            if (!_sawFirstPacket)
            {
                _sawFirstPacket = true;
                string info = $"[TacticsOverhaul] First telemetry packet received (raw={arg}).";
                _logger?.WriteLineAsync(info, Color.LimeGreen);
                if (_config.LogToFile)
                    EnqueueFileLine(info);
            }

            if (arg < 100_000_000 || arg >= 400_000_000)
            {
                if (_unexpectedPacketCount < 10)
                {
                    _unexpectedPacketCount++;
                    string warn = $"[TacticsOverhaul] Unexpected DBG_PUT raw arg={arg} (0x{arg:X8})";
                    _logger?.WriteLineAsync(warn, Color.Orange);
                    if (_config.LogToFile)
                        EnqueueFileLine(warn);
                }
                return;
            }

            string? line = _decoder.Feed(arg);
            if (line != null)
            {
                _logger?.WriteLineAsync(line, Color.LightSkyBlue);
                if (_config.LogToFile)
                {
                    EnqueueFileLine(line);
                }
            }
        }
        catch (Exception ex)
        {
            if (_errorCount < 10)
            {
                _errorCount++;
                string err = $"[TacticsOverhaul] Error in HandleDbgPut: {ex.GetType().Name}: {ex.Message}";
                _logger?.WriteLineAsync(err, Color.OrangeRed);
                if (_config.LogToFile)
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
                StartOneShotPlayerAiRamCheck();
            }
            else
            {
                _logger?.WriteLineAsync("[TacticsOverhaul] Debug logging DISABLED.", Color.Gray);
            }
        }
    }

    private void AnnounceEnabled()
    {
        string fileHint = _config.LogToFile ? $" (file: {_logFilePath})" : " (console only)";
        string msg = $"[TacticsOverhaul] Debug logging ENABLED{fileHint} | Hook slot=0x{(nint)_patchedFnSlot:X}, orig=0x{_originalFnPtr:X}, ctxGlobal=0x{s_currentScriptCtxPtrAddr:X}";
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

                while (_fileQueue.TryDequeue(out string? line))
                {
                    writer.WriteLine(line);
                }
            }
            catch (Exception ex)
            {
                if (_errorCount < 10)
                {
                    _errorCount++;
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
