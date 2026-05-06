using airWindows.Core;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("=== airWindows Phase 1 -- Bluetooth Test CLI ===");
Console.WriteLine();

// -- Get target MAC --
string? mac;
while (true)
{
    Console.Write("Enter AirPods MAC address (e.g., A1:B2:C3:D4:E5:F6): ");
    mac = Console.ReadLine()?.Trim();

    if (string.IsNullOrWhiteSpace(mac))
    {
        Console.WriteLine("[ERR] MAC address cannot be empty.");
        continue;
    }

    ulong addr = BluetoothController.MacToUlong(mac);
    if (addr == 0)
    {
        Console.WriteLine("[ERR] Invalid MAC format. Use 12 hex digits with optional separators.");
        continue;
    }

    Console.WriteLine($"[OK]  Parsed -> {BluetoothController.MacToString(addr)}");
    break;
}

Console.WriteLine();
Console.WriteLine("-- Paired Bluetooth Devices --");

var paired = BluetoothController.EnumeratePairedDevices();
if (paired.Count == 0)
    Console.WriteLine("  (none found)");
else
    foreach (var (name, addr) in paired)
        Console.WriteLine($"  {BluetoothController.MacToString(addr)}  {name}");

Console.WriteLine();

// -- Interactive loop --
using var controller = new BluetoothController();

while (true)
{
    Console.WriteLine("----------------------------------------------");
    Console.WriteLine($"Target: {mac}");
    Console.WriteLine("  1 - Connect");
    Console.WriteLine("  2 - Disconnect");
    Console.WriteLine("  3 - BLE-only release");
    Console.WriteLine("  Q - Quit");
    Console.Write("> ");

    string? key = Console.ReadLine()?.Trim()?.ToUpperInvariant();

    switch (key)
    {
        case "1": await RunConnect(controller, mac); break;
        case "2": await RunDisconnect(controller, mac); break;
        case "3": await RunBleOnly(controller, mac); break;
        case "Q":
            Console.WriteLine("Exiting.");
            return 0;
        default:
            Console.WriteLine("[?] Unknown option.");
            break;
    }
}

// -- Flow implementations --

static async Task RunConnect(BluetoothController ctrl, string mac)
{
    Console.WriteLine();
    Console.WriteLine($"--- CONNECT [{DateTime.Now:HH:mm:ss.fff}] ---");

    var r = await ctrl.ConnectClassicAsync(mac);

    if (r.WasAlreadyConnected)
    {
        Console.WriteLine("[SKIP] Already connected - no-op");
        return;
    }

    if (!r.HadStaleState)
    {
        // Normal path
        PrintResult("[", "ENABLE A2DP", r.EnableA2dpResult);
        PrintResult("[", "ENABLE HFP ", r.EnableHfpResult);
    }
    else
    {
        // Stale-state recovery path
        Console.WriteLine("[WARN] ENABLE failed - trying DISABLE->ENABLE recovery");
        PrintResult("[", "DISABLE A2DP (reset)", r.StaleStateDisableA2dpResult);
        PrintResult("[", "DISABLE HFP  (reset)", r.StaleStateDisableHfpResult);
        PrintResult("[", "ENABLE  A2DP (retry)", r.EnableA2dpResult);
        PrintResult("[", "ENABLE  HFP  (retry)", r.EnableHfpResult);
    }

    Console.WriteLine(r.Success
        ? "[PASS] AirPods connected"
        : "[FAIL] Connection failed");
    Console.WriteLine();
}

static async Task RunDisconnect(BluetoothController ctrl, string mac)
{
    Console.WriteLine();
    Console.WriteLine($"--- DISCONNECT [{DateTime.Now:HH:mm:ss.fff}] ---");

    var r = await ctrl.DisconnectClassicAsync(mac);

    if (r.WasAlreadyDisconnected)
    {
        Console.WriteLine("[SKIP] Already disconnected - no-op");
        return;
    }

    PrintResult("[", "DISABLE A2DP", r.DisableA2dpResult);
    PrintResult("[", "DISABLE HFP ", r.DisableHfpResult);

    Console.WriteLine(r.BleReleased
        ? "[ OK ] BLE released (Dispose + GC)"
        : "[WARN] BLE release failed");

    Console.WriteLine(r.Success
        ? "[PASS] AirPods disconnected"
        : "[FAIL] Disconnect failed");
    Console.WriteLine();
}

static async Task RunBleOnly(BluetoothController ctrl, string mac)
{
    Console.WriteLine();
    Console.WriteLine($">>> BLE-ONLY RELEASE [{DateTime.Now:HH:mm:ss.fff}]");

    bool ok = await ctrl.ReleaseBleChannelAsync(mac);
    Console.WriteLine(ok
        ? "    [PASS] BLE channel released."
        : "    [WARN] BLE release failed.");
}

static void PrintResult(string prefix, string label, (bool Success, uint Error) r)
{
    if (r.Success)
        Console.WriteLine($"{prefix} OK ] {label}");
    else
        Console.WriteLine($"{prefix}FAIL] {label}  (err 0x{r.Error:X8} / {r.Error})");
}
