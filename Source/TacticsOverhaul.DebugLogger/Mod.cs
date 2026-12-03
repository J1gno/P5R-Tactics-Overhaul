using System.Diagnostics;
using System.Drawing;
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

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DbgPutDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetIntArgDelegate(int index);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    private IModLoader? _modLoader;
    private ILogger? _logger;
    private Config _config = new();
    private string _modDir = string.Empty;
    private string _logFilePath = string.Empty;

    private readonly TurnDecoder _decoder = new();
    private readonly object _logLock = new();
    private bool _wroteSessionHeader;
    private bool _sawFirstPacket;
    private int _unexpectedPacketCount;
    private int _errorCount;

    private DbgPutDelegate? _dbgPutDelegate;
    private GetIntArgDelegate? _getIntArg;
    private IntPtr* _patchedFnSlot;
    private IntPtr _originalFnPtr;
    private nint _getIntArgAddr;

    public void StartEx(IModLoaderV1 loader, IModConfigV1 modConfig)
    {
        _modLoader = (IModLoader)loader;
        _logger = (ILogger)_modLoader.GetLogger();
        _modDir = _modLoader.GetDirectoryForModId(modConfig.ModId);
        _logFilePath = Path.Combine(_modDir, "TacticsOverhaul_Debug.log");

        string configDir = _modLoader.GetModConfigDirectory(modConfig.ModId);
        var configurator = new Configurator(configDir);
        configurator.SetModDirectory(_modDir);
        _config = configurator.GetConfig();
        _config.ConfigurationUpdated += OnConfigUpdated;

        if (!_modLoader.GetController<IStartupScanner>().TryGetTarget(out var startupScanner) || startupScanner == null)
        {
            _logger.WriteLine("[TacticsOverhaul] Warning: Reloaded.Memory.SigScan.ReloadedII not found; Debug Logger hook disabled.", Color.Orange);
            return;
        }

        nint baseAddress = Process.GetCurrentProcess().MainModule!.BaseAddress;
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
            CommSection aiSec = sections[2];

            if (commonSec.Entries == null || commonSec.Count <= DbgPutIndex)
            {
                _logger?.WriteLine("[TacticsOverhaul] Warning: Invalid Common COMM table layout; Debug Logger hook skipped.", Color.Orange);
                return;
            }

            if (aiSec.Entries == null || aiSec.Count == 0 || aiSec.Entries[0].FnPtr == IntPtr.Zero)
            {
                _logger?.WriteLine("[TacticsOverhaul] Warning: Invalid AI COMM table layout; Debug Logger hook skipped.", Color.Orange);
                return;
            }

            // Validate DBG_PUT arg count (1) and dynamically resolve GetIntArg from AI_RND (table[2][0])
            CommEntry* dbgPutEntry = &commonSec.Entries[DbgPutIndex];
            if (dbgPutEntry->ArgCount != 1)
            {
                _logger?.WriteLine($"[TacticsOverhaul] Warning: Unexpected DBG_PUT argCount={dbgPutEntry->ArgCount}; Debug Logger hook skipped.", Color.Orange);
                return;
            }

            nint aiRndFn = aiSec.Entries[0].FnPtr;
            if (*(byte*)(aiRndFn + 8) != 0xE8)
            {
                _logger?.WriteLine("[TacticsOverhaul] Warning: Could not verify GetIntArg call in AI_RND; Debug Logger hook skipped.", Color.Orange);
                return;
            }

            int relCall = *(int*)(aiRndFn + 9);
            nint getIntArgAddr = aiRndFn + 13 + relCall;
            _getIntArgAddr = getIntArgAddr;

            _getIntArg = Marshal.GetDelegateForFunctionPointer<GetIntArgDelegate>(getIntArgAddr);
            _dbgPutDelegate = OnDbgPut;
            IntPtr newFnPtr = Marshal.GetFunctionPointerForDelegate(_dbgPutDelegate);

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

    private int OnDbgPut()
    {
        if (!_config.EnableDebugLogging || _getIntArg == null)
            return 1;

        try
        {
            int arg = _getIntArg(0);
            if (!_sawFirstPacket)
            {
                _sawFirstPacket = true;
                string info = $"[TacticsOverhaul] First telemetry packet received (raw={arg}).";
                _logger?.WriteLineAsync(info, Color.LimeGreen);
                if (_config.LogToFile)
                    AppendToLogFile(info);
            }

            if (arg < 100_000_000 || arg >= 400_000_000)
            {
                if (_unexpectedPacketCount < 10)
                {
                    _unexpectedPacketCount++;
                    string warn = $"[TacticsOverhaul] Unexpected DBG_PUT raw arg={arg} (0x{arg:X8})";
                    _logger?.WriteLineAsync(warn, Color.Orange);
                    if (_config.LogToFile)
                        AppendToLogFile(warn);
                }
                return 1;
            }

            string? line = _decoder.Feed(arg);
            if (line != null)
            {
                _logger?.WriteLineAsync(line, Color.LightSkyBlue);
                if (_config.LogToFile)
                {
                    AppendToLogFile(line);
                }
            }
        }
        catch (Exception ex)
        {
            if (_errorCount < 10)
            {
                _errorCount++;
                string err = $"[TacticsOverhaul] Error in OnDbgPut: {ex.GetType().Name}: {ex.Message}";
                _logger?.WriteLineAsync(err, Color.OrangeRed);
                if (_config.LogToFile)
                    AppendToLogFile(err);
            }
        }

        return 1;
    }

    private void OnConfigUpdated(IUpdatableConfigurable updated)
    {
        if (updated is Config cfg)
        {
            _config = cfg;
            if (_config.EnableDebugLogging)
            {
                AnnounceEnabled();
            }
            else
            {
                _logger?.WriteLine("[TacticsOverhaul] Debug logging DISABLED.", Color.Gray);
            }
        }
    }

    private void AnnounceEnabled()
    {
        string fileHint = _config.LogToFile ? $" (file: {_logFilePath})" : " (console only)";
        string msg = $"[TacticsOverhaul] Debug logging ENABLED{fileHint} | Hook slot=0x{(nint)_patchedFnSlot:X}, orig=0x{_originalFnPtr:X}, GetIntArg=0x{_getIntArgAddr:X}";
        _logger?.WriteLine(msg, Color.LimeGreen);
        if (_config.LogToFile)
        {
            AppendToLogFile(msg);
        }
    }

    private void AppendToLogFile(string line)
    {
        try
        {
            lock (_logLock)
            {
                if (!_wroteSessionHeader)
                {
                    _wroteSessionHeader = true;
                    string header = $"{Environment.NewLine}=== Tactics Overhaul Debug Log Session ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ==={Environment.NewLine}";
                    File.AppendAllText(_logFilePath, header);
                }
                File.AppendAllText(_logFilePath, line + Environment.NewLine);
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
