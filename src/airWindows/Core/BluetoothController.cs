using System.Runtime.InteropServices;
using Windows.Devices.Bluetooth;

namespace airWindows.Core;

public sealed class BluetoothController : IDisposable
{
    public static readonly Guid A2dpGuid = new("{0000110B-0000-1000-8000-00805F9B34FB}");
    public static readonly Guid HfpGuid  = new("{0000111E-0000-1000-8000-00805F9B34FB}");

    private const uint BLUETOOTH_SERVICE_DISABLE = 0x00;
    private const uint BLUETOOTH_SERVICE_ENABLE  = 0x01;
    private const uint ERROR_NOT_FOUND      = 1168;
    private const uint ERROR_INVALID_PARAM  = 87;    // transient, worth retrying
    private const int  RETRY_DELAY_MS       = 200;

    private bool _disposed;
    private BluetoothLEDevice? _activeBleDevice;

    // ═══════════════════════════════════════════════════════════════════════════
    //  Win32 P/Invoke — bthprops.cpl
    // ═══════════════════════════════════════════════════════════════════════════

    [DllImport("bthprops.cpl", SetLastError = true, EntryPoint = "BluetoothSetServiceState")]
    private static extern uint BluetoothSetServiceState(
        IntPtr hRadio,
        ref BLUETOOTH_DEVICE_INFO pbtdi,
        ref Guid pGuidService,
        uint dwServiceFlags);

    [DllImport("bthprops.cpl", SetLastError = true, EntryPoint = "BluetoothFindFirstDevice")]
    private static extern IntPtr BluetoothFindFirstDevice(
        ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp,
        ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true, EntryPoint = "BluetoothFindNextDevice")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(
        IntPtr hFind,
        ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true, EntryPoint = "BluetoothFindDeviceClose")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

    // ═══════════════════════════════════════════════════════════════════════════
    //  Native Structs — win-x64 layout
    // ═══════════════════════════════════════════════════════════════════════════

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public uint   dwSize;
        public ulong  Address;
        public uint   ulClassofDevice;
        public int    fConnected;
        public int    fRemembered;
        public int    fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public uint   dwSize;
        public int    fReturnAuthenticated;
        public int    fReturnRemembered;
        public int    fReturnUnknown;
        public int    fReturnConnected;
        public int    fIssueInquiry;
        public byte   cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  MAC Helpers
    // ═══════════════════════════════════════════════════════════════════════════

    public static ulong MacToUlong(string mac)
    {
        ArgumentNullException.ThrowIfNull(mac);
        Span<char> hex = stackalloc char[12];
        int pos = 0;
        foreach (char c in mac)
        {
            if (c is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f')
            {
                if (pos >= 12) return 0;
                hex[pos++] = c;
            }
        }
        if (pos != 12) return 0;

        ulong result = 0;
        for (int i = 0; i < 12; i++)
        {
            result <<= 4;
            char c = hex[i];
            result |= c switch
            {
                >= '0' and <= '9' => (ulong)(c - '0'),
                >= 'A' and <= 'F' => (ulong)(c - 'A' + 10),
                >= 'a' and <= 'f' => (ulong)(c - 'a' + 10),
                _ => 0
            };
        }
        return result;
    }

    public static string MacToString(ulong address)
    {
        Span<char> buf = stackalloc char[17];
        for (int i = 10; i >= 0; i -= 2)
        {
            byte b = (byte)((address >> (i * 4)) & 0xFF);
            int baseIdx = (5 - i / 2) * 3;
            buf[baseIdx]     = ToHexUpper((byte)(b >> 4));
            buf[baseIdx + 1] = ToHexUpper((byte)(b & 0x0F));
            if (i > 0) buf[baseIdx + 2] = ':';
        }
        return new string(buf);
        static char ToHexUpper(byte n) => (char)(n < 10 ? '0' + n : 'A' + n - 10);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  Real connection-state query
    // ═══════════════════════════════════════════════════════════════════════════

    public static bool IsDeviceConnected(ulong address)
    {
        BLUETOOTH_DEVICE_SEARCH_PARAMS sp = default;
        sp.dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>();
        sp.fReturnAuthenticated = 1;
        sp.fReturnRemembered    = 1;
        sp.fReturnConnected     = 1;
        sp.fReturnUnknown       = 0;
        sp.fIssueInquiry        = 0;
        sp.cTimeoutMultiplier   = 0;
        sp.hRadio               = IntPtr.Zero;

        BLUETOOTH_DEVICE_INFO di = default;
        di.dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();

        IntPtr hFind = BluetoothFindFirstDevice(ref sp, ref di);
        if (hFind == IntPtr.Zero) return false;

        try
        {
            do
            {
                if (di.Address == address)
                    return di.fConnected != 0;
                di.dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();
            }
            while (BluetoothFindNextDevice(hFind, ref di));
        }
        finally
        {
            BluetoothFindDeviceClose(hFind);
        }

        return false;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  Connect — fast path
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Connect AirPods for classic Bluetooth audio.
    ///
    /// Fast path (normal): IsDeviceConnected check → parallel ENABLE A2DP+HFP.
    /// Stale-state recovery: if the PC stack had stale state (iPhone stole),
    ///   parallel DISABLE → parallel ENABLE.
    ///
    /// No BLE pre-connect, no inter-step delays, retry only on error 87 at 200ms.
    /// </summary>
    public async Task<ConnectResult> ConnectClassicAsync(string macAddress)
    {
        ulong address = MacToUlong(macAddress);
        if (address == 0)
            throw new ArgumentException($"Invalid MAC address: {macAddress}", nameof(macAddress));

        var result = new ConnectResult();

        // Already genuinely connected — no-op
        if (IsDeviceConnected(address))
        {
            result.Success = true;
            result.WasAlreadyConnected = true;
            result.Message = "Already connected.";
            return result;
        }

        // Fast path: parallel ENABLE A2DP + HFP, retry only on error 87
        var tA2dp = SetServiceStateWithRetry(IntPtr.Zero, address, A2dpGuid, BLUETOOTH_SERVICE_ENABLE);
        var tHfp  = SetServiceStateWithRetry(IntPtr.Zero, address, HfpGuid,  BLUETOOTH_SERVICE_ENABLE);
        await Task.WhenAll(tA2dp, tHfp);

        (bool a2dpOk, uint a2dpErr) = tA2dp.Result;
        (bool hfpOk,  uint hfpErr)  = tHfp.Result;
        result.EnableA2dpResult = (a2dpOk, a2dpErr);
        result.EnableHfpResult  = (hfpOk,  hfpErr);

        // Verify: did the device actually connect?
        if (a2dpOk && hfpOk && IsDeviceConnected(address))
        {
            result.Success = true;
            return result;
        }

        // ── Stale-state recovery ─────────────────────────────────────────
        // ENABLE either failed or was a no-op against stale state.
        // Parallel DISABLE to reset the stack, then parallel ENABLE retry.
        result.HadStaleState = true;

        // DISABLE: single attempt per service (no retry — we just need to
        // nudge the stack state; if it fails, the ENABLE is the real fix)
        var dA2dp = SetServiceStateOnce(IntPtr.Zero, address, A2dpGuid, BLUETOOTH_SERVICE_DISABLE);
        var dHfp  = SetServiceStateOnce(IntPtr.Zero, address, HfpGuid,  BLUETOOTH_SERVICE_DISABLE);
        await Task.WhenAll(dA2dp, dHfp);

        (bool dA2dpOk, uint dA2dpErr) = dA2dp.Result;
        (bool dHfpOk,  uint dHfpErr)  = dHfp.Result;
        result.StaleStateDisableA2dpResult = (dA2dpOk, dA2dpErr);
        result.StaleStateDisableHfpResult  = (dHfpOk,  dHfpErr);

        // ENABLE retry with full retry logic
        tA2dp = SetServiceStateWithRetry(IntPtr.Zero, address, A2dpGuid, BLUETOOTH_SERVICE_ENABLE);
        tHfp  = SetServiceStateWithRetry(IntPtr.Zero, address, HfpGuid,  BLUETOOTH_SERVICE_ENABLE);
        await Task.WhenAll(tA2dp, tHfp);

        (a2dpOk, a2dpErr) = tA2dp.Result;
        (hfpOk,  hfpErr)  = tHfp.Result;
        result.EnableA2dpResult = (a2dpOk, a2dpErr);
        result.EnableHfpResult  = (hfpOk,  hfpErr);

        result.Success = a2dpOk && hfpOk;
        return result;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  Disconnect — fast path
    // ═══════════════════════════════════════════════════════════════════════════

    public async Task<DisconnectResult> DisconnectClassicAsync(string macAddress)
    {
        ulong address = MacToUlong(macAddress);
        if (address == 0)
            throw new ArgumentException($"Invalid MAC address: {macAddress}", nameof(macAddress));

        var result = new DisconnectResult();

        if (!IsDeviceConnected(address))
        {
            result.Success = true;
            result.WasAlreadyDisconnected = true;
            result.Message = "Already disconnected.";
            return result;
        }

        // Parallel DISABLE
        var tHfp  = SetServiceStateWithRetry(IntPtr.Zero, address, HfpGuid,  BLUETOOTH_SERVICE_DISABLE);
        var tA2dp = SetServiceStateWithRetry(IntPtr.Zero, address, A2dpGuid, BLUETOOTH_SERVICE_DISABLE);
        await Task.WhenAll(tHfp, tA2dp);

        (bool hfpOk,  uint hfpErr)  = tHfp.Result;
        (bool a2dpOk, uint a2dpErr) = tA2dp.Result;

        result.DisableHfpResult  = (hfpOk  || hfpErr  == ERROR_NOT_FOUND, hfpErr);
        result.DisableA2dpResult = (a2dpOk || a2dpErr == ERROR_NOT_FOUND, a2dpErr);

        result.BleReleased = await ReleaseBleChannelInternalAsync(address);
        result.Success = true;
        return result;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  BLE Side-Channel (public, on-demand only — not in hot path)
    // ═══════════════════════════════════════════════════════════════════════════

    public async Task<bool> ReleaseBleChannelAsync(string macAddress)
    {
        ulong address = MacToUlong(macAddress);
        if (address == 0)
            throw new ArgumentException($"Invalid MAC address: {macAddress}", nameof(macAddress));
        return await ReleaseBleChannelInternalAsync(address);
    }

    private async Task<bool> ReleaseBleChannelInternalAsync(ulong address)
    {
        try
        {
            if (_activeBleDevice is not null)
            {
                _activeBleDevice.Dispose();
                _activeBleDevice = null;
            }

            var bleDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
            bleDevice?.Dispose();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  Device Enumeration
    // ═══════════════════════════════════════════════════════════════════════════

    public static List<(string Name, ulong Address)> EnumeratePairedDevices()
    {
        var devices = new List<(string Name, ulong Address)>();
        BLUETOOTH_DEVICE_SEARCH_PARAMS sp = default;
        sp.dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>();
        sp.fReturnAuthenticated = 1;
        sp.fReturnRemembered    = 1;
        sp.fReturnConnected     = 1;
        sp.fReturnUnknown       = 0;
        sp.fIssueInquiry        = 0;
        sp.cTimeoutMultiplier   = 0;
        sp.hRadio               = IntPtr.Zero;

        BLUETOOTH_DEVICE_INFO di = default;
        di.dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();

        IntPtr hFind = BluetoothFindFirstDevice(ref sp, ref di);
        if (hFind == IntPtr.Zero) return devices;

        try
        {
            do
            {
                devices.Add((di.szName, di.Address));
                di.dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();
            }
            while (BluetoothFindNextDevice(hFind, ref di));
        }
        finally
        {
            BluetoothFindDeviceClose(hFind);
        }
        return devices;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  Service-state helpers
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Retry loop with 200ms backoff, only on ERROR_INVALID_PARAM (87).
    /// Other errors fail immediately — they won't recover with a retry.
    /// </summary>
    private static async Task<(bool Success, uint LastError)> SetServiceStateWithRetry(
        IntPtr hRadio, ulong address, Guid serviceGuid, uint flags)
    {
        BLUETOOTH_DEVICE_INFO devInfo = default;
        devInfo.dwSize  = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();
        devInfo.Address = address;

        uint lastErr = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Marshal.SetLastSystemError(0);
            uint err = BluetoothSetServiceState(hRadio, ref devInfo, ref serviceGuid, flags);

            if (err == 0) return (true, 0);

            lastErr = err != 0 ? err : (uint)Marshal.GetLastWin32Error();

            // Only error 87 is known to be transient
            if (lastErr != ERROR_INVALID_PARAM)
                return (false, lastErr);

            if (attempt < 2)
                await Task.Delay(RETRY_DELAY_MS);
        }

        return (false, lastErr);
    }

    /// <summary>Single attempt, no retry — used for DISABLE in stale-state recovery.</summary>
    private static Task<(bool Success, uint LastError)> SetServiceStateOnce(
        IntPtr hRadio, ulong address, Guid serviceGuid, uint flags)
    {
        BLUETOOTH_DEVICE_INFO devInfo = default;
        devInfo.dwSize  = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();
        devInfo.Address = address;

        Marshal.SetLastSystemError(0);
        uint err = BluetoothSetServiceState(hRadio, ref devInfo, ref serviceGuid, flags);

        if (err == 0) return Task.FromResult((true, (uint)0));

        uint lastErr = err != 0 ? err : (uint)Marshal.GetLastWin32Error();
        return Task.FromResult((false, lastErr));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  IDisposable
    // ═══════════════════════════════════════════════════════════════════════════

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _activeBleDevice?.Dispose();
        _activeBleDevice = null;
    }
}

// ── Result Types ─────────────────────────────────────────────────────────────

public sealed class ConnectResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public bool WasAlreadyConnected { get; set; }
    public bool HadStaleState { get; set; }
    public (bool Success, uint LastError) EnableA2dpResult { get; set; }
    public (bool Success, uint LastError) EnableHfpResult { get; set; }
    public (bool Success, uint LastError) StaleStateDisableA2dpResult { get; set; }
    public (bool Success, uint LastError) StaleStateDisableHfpResult { get; set; }
}

public sealed class DisconnectResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public bool WasAlreadyDisconnected { get; set; }
    public bool BleReleased { get; set; }
    public (bool Success, uint LastError) DisableHfpResult { get; set; }
    public (bool Success, uint LastError) DisableA2dpResult { get; set; }
}
