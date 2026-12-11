using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PortScanner.Server;

/// <summary>
/// Обнаружение устройств в локальной сети — режим «как Advanced IP Scanner».
/// Устройство считается найденным, если ответило на ICMP-ping, ARP-запрос
/// или TCP-соединение на один из типовых портов. Дополнительно определяются
/// имя (обратный DNS), MAC/производитель и открытые службы.
/// </summary>
public sealed class NetworkScanService
{
    public sealed record NetScanRequest(
        string? Ranges, int TimeoutMs,
        bool Services = true, bool ResolveNames = true, string Profile = "auto");

    public sealed record ServiceInfo(int Port, string Label);

    public sealed record DeviceResult(
        string Ip, string? Name, string? Mac, string? Vendor,
        long RttMs, string Via, ServiceInfo[] Services);

    public sealed record NetScanStatus(
        int Scanned, int Total, IReadOnlyList<DeviceResult> Devices,
        bool Running, string? Error, bool Paused, string? Range, int Timeout);

    public sealed record LocalNetwork(
        string Address, string Mask, int Prefix, string Network,
        string First, string Last, int Count,
        string SuggestedStart, string SuggestedEnd,
        string InterfaceName, string InterfaceDescription);

    public sealed record LocalPort(
        int Port, string Protocol, bool AllInterfaces,
        bool LoopbackOnly, string[] Addresses);

    // Порты, по которым проверяем устройство, если ICMP и ARP недоступны.
    // Достаточно одного ответа, чтобы считать хост живым.
    private static readonly (int Port, string Label)[] QuickPorts =
    {
        (80, "HTTP"), (443, "HTTPS"), (445, "SMB"), (22, "SSH"), (3389, "RDP"),
        (139, "NetBIOS"), (8080, "HTTP-alt"), (9100, "Принтер"), (554, "RTSP"),
        (502, "Modbus"), (23, "Telnet"), (21, "FTP"),
    };

    // Типовые службы для колонки «Открытые службы».
    private static readonly (int Port, string Label)[] ServicePorts =
    {
        (21, "FTP"), (22, "SSH"), (23, "Telnet"), (25, "SMTP"), (53, "DNS"),
        (80, "HTTP"), (110, "POP3"), (135, "RPC"), (139, "NetBIOS"), (143, "IMAP"),
        (443, "HTTPS"), (445, "SMB"), (502, "Modbus"), (554, "RTSP"), (631, "IPP"),
        (1433, "MSSQL"), (1883, "MQTT"), (3306, "MySQL"), (3389, "RDP"),
        (4840, "OPC UA"), (5432, "PostgreSQL"), (5900, "VNC"), (8080, "HTTP-alt"),
        (8443, "HTTPS-alt"), (9100, "Принтер"), (9600, "FINS"),
        (11740, "CODESYS"), (44818, "EtherNet/IP"),
    };

    // Небольшой справочник OUI — только распространённые в локальных сетях
    // производители. Неизвестный префикс честно остаётся без названия.
    private static readonly Dictionary<string, string> OuiVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["08:00:27"] = "VirtualBox",
        ["0A:00:27"] = "VirtualBox",
        ["00:0C:29"] = "VMware",
        ["00:50:56"] = "VMware",
        ["00:05:69"] = "VMware",
        ["00:1C:14"] = "VMware",
        ["B8:27:EB"] = "Raspberry Pi",
        ["DC:A6:32"] = "Raspberry Pi",
        ["E4:5F:01"] = "Raspberry Pi",
        ["D8:3A:DD"] = "Raspberry Pi",
        ["24:0A:C4"] = "Espressif",
        ["30:AE:A4"] = "Espressif",
        ["3C:71:BF"] = "Espressif",
        ["84:CC:A8"] = "Espressif",
        ["00:11:32"] = "Synology",
        ["00:09:0F"] = "Fortinet",
        ["00:1C:42"] = "Parallels",
        ["00:15:5D"] = "Hyper-V",
        ["00:16:3E"] = "Xen",
        ["52:54:00"] = "QEMU/KVM",
    };

    private const int MaxHosts = 65536;

    private readonly object _gate = new();
    private readonly List<DeviceResult> _devices = new();
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private int _scanned;
    private int _total;
    private bool _running;
    private volatile bool _paused;
    private volatile int _adaptiveTimeout = 600;
    private string? _error;
    private string? _range;

    public string? Start(NetScanRequest req)
    {
        if (!TryParseRanges(req.Ranges, out var addresses, out var parseError))
            return parseError;
        if (req.TimeoutMs is < 100 or > 10000)
            return "Таймаут должен быть от 100 до 10000 мс.";

        lock (_gate)
        {
            if (_running)
                return "Сканирование сети уже выполняется. Дождитесь завершения или отмените его.";

            // Ставим флаг сразу: иначе двойной клик по «Сканировать» успевает
            // запустить второй проход до того, как RunAsync выставит _running.
            _running = true;
            _scanned = 0;
            _total = addresses.Count;
            _error = null;
            _range = BuildRangeSummary(req.Ranges!, addresses.Count);
            _devices.Clear();
            _seen.Clear();
            // AUTO: стартовое значение, дальше подстраиваем по реальному RTT.
            _adaptiveTimeout = req.Profile == "auto"
                ? Math.Clamp(req.TimeoutMs, 400, 5000)
                : req.TimeoutMs;
        }

        _cts = new CancellationTokenSource();
        _paused = false;
        var token = _cts.Token;
        _ = Task.Run(() => RunAsync(req, addresses, token), token);
        return null;
    }

    public bool TogglePause()
    {
        _paused = !_paused;
        return _paused;
    }

    public NetScanStatus GetStatus()
    {
        lock (_gate)
        {
            return new NetScanStatus(_scanned, _total, _devices.ToArray(), _running, _error, _paused, _range, _adaptiveTimeout);
        }
    }

    public void Cancel()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Очищает найденные устройства и прогресс завершённого прохода.</summary>
    public bool Clear()
    {
        lock (_gate)
        {
            if (_running)
                return false;

            _devices.Clear();
            _seen.Clear();
            _scanned = 0;
            _total = 0;
            _error = null;
            _range = null;
            _paused = false;
            _adaptiveTimeout = 600;
            return true;
        }
    }

    private async Task RunAsync(NetScanRequest req, IReadOnlyList<IPAddress> addresses, CancellationToken ct)
    {
        lock (_gate)
        {
            _devices.Clear();
            _seen.Clear();
            _scanned = 0;
            _total = addresses.Count;
            _error = null;
            _running = true;
        }

        var parallelism = req.Profile switch
        {
            "wan" => 24,
            "auto" => 48,
            _ => 96,
        };

        string? error = null;
        try
        {
            await Parallel.ForEachAsync(addresses,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
                async (ip, token) =>
                {
                    try
                    {
                        while (_paused && !token.IsCancellationRequested)
                            await Task.Delay(150, token);

                        var device = await ProbeHostAsync(ip, req, token);
                        if (device is not null)
                            AddDevice(device);
                    }
                    catch (OperationCanceledException) { }
                    catch { /* одно устройство не должно ронять всё сканирование */ }
                    finally
                    {
                        Interlocked.Increment(ref _scanned);
                    }
                });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        Finish(error);
    }

    private async Task<DeviceResult?> ProbeHostAsync(IPAddress ip, NetScanRequest req, CancellationToken ct)
    {
        var effectiveTimeout = req.Profile == "auto"
            ? Math.Clamp(_adaptiveTimeout, 400, 5000)
            : req.TimeoutMs;
        var pingTimeout = Math.Clamp(Math.Min(effectiveTimeout, 2000), 150, 2000);
        var via = "";
        long rtt = 0;

        // 1. ICMP-ping — самый быстрый и информативный способ.
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(ip, pingTimeout);
            if (reply.Status == IPStatus.Success)
            {
                rtt = reply.RoundtripTime;
                via = "ping";

                // AUTO: подстраиваем рабочий таймаут по реальному RTT, сглаживая
                // отдельные выбросы, чтобы сканирование не «дёргалось».
                if (req.Profile == "auto")
                {
                    var calibrated = (int)Math.Clamp(rtt * 8 + 200, 400L, 5000L);
                    var current = _adaptiveTimeout;
                    _adaptiveTimeout = (int)Math.Clamp((current * 3 + calibrated) / 4, 400, 5000);
                }
            }
        }
        catch { }

        // 2. ARP (Windows): находит даже устройства, которые не отвечают на ICMP
        //    и не имеют открытых TCP-портов. Заодно даёт MAC-адрес.
        string? mac = null;
        if (OperatingSystem.IsWindows())
        {
            try { mac = await Task.Run(() => TrySendArp(ip), ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
            if (mac is not null && via.Length == 0)
                via = "arp";
        }

        // 3. TCP-пробы по типовым портам — для сетей, где ICMP и ARP недоступны.
        ServiceInfo? quickService = null;
        if (via.Length == 0)
        {
            try { quickService = await ProbeQuickTcpAsync(ip, effectiveTimeout, ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
            if (quickService is not null)
                via = "tcp";
        }

        if (via.Length == 0)
            return null; // устройство не ответило ни одним способом

        // MAC из /proc/net/arp (Linux/Android) — если Windows-ARP не сработал.
        mac ??= TryProcArp(ip);
        if (mac is not null)
            mac = mac.Replace('-', ':').ToUpperInvariant();

        string? name = null;
        if (req.ResolveNames)
        {
            try { name = await ResolveNameAsync(ip, ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        var services = new List<ServiceInfo>();
        if (quickService is not null)
            services.Add(quickService);

        if (req.Services)
        {
            try
            {
                foreach (var service in await DetectServicesAsync(ip, effectiveTimeout, ct))
                    if (services.All(s => s.Port != service.Port))
                        services.Add(service);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        services.Sort((a, b) => a.Port.CompareTo(b.Port));
        return new DeviceResult(
            ip.ToString(), name, mac,
            mac is null ? null : MacVendor(mac),
            rtt, via, services.ToArray());
    }

    private static async Task<ServiceInfo?> ProbeQuickTcpAsync(IPAddress ip, int timeoutMs, CancellationToken ct)
    {
        var perPort = Math.Clamp(timeoutMs / 2, 150, 800);
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(Math.Clamp(timeoutMs * 2, 500, 2500));

        var tasks = QuickPorts
            .Select(async port => (port.Port, port.Label, Ok: await TryTcpAsync(ip, port.Port, perPort, overall.Token)))
            .ToList();

        try
        {
            while (tasks.Count > 0)
            {
                var done = await Task.WhenAny(tasks);
                tasks.Remove(done);
                var result = await done;
                if (result.Ok)
                {
                    overall.Cancel();
                    return new ServiceInfo(result.Port, result.Label);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }

        return null;
    }

    private static async Task<List<ServiceInfo>> DetectServicesAsync(IPAddress ip, int timeoutMs, CancellationToken ct)
    {
        var found = new ConcurrentBag<ServiceInfo>();
        var perPort = Math.Clamp(timeoutMs, 150, 1200);

        await Parallel.ForEachAsync(ServicePorts,
            new ParallelOptions { MaxDegreeOfParallelism = 12, CancellationToken = ct },
            async (service, token) =>
            {
                if (await TryTcpAsync(ip, service.Port, perPort, token))
                    found.Add(new ServiceInfo(service.Port, service.Label));
            });

        return found.ToList();
    }

    private static async Task<bool> TryTcpAsync(IPAddress ip, int port, int timeoutMs, CancellationToken ct)
    {
        using var tcp = new TcpClient(ip.AddressFamily);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            await tcp.ConnectAsync(ip, port, timeoutCts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string?> ResolveNameAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(ip).WaitAsync(TimeSpan.FromMilliseconds(1800), ct);
            var name = entry.HostName;
            if (!string.IsNullOrWhiteSpace(name) && name != ip.ToString())
                return name;
        }
        catch { }
        return null;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint phyAddrLen);

    private static string? TrySendArp(IPAddress ip)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            // SendARP принимает IP как DWORD в порядке, который на Windows (little-endian)
            // получается именно BitConverter.ToUInt32. Проверено на реальном шлюзе:
            // «правильный» big-endian вариант возвращает ERROR_BAD_NET_NAME (67).
            var dest = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
            var mac = new byte[6];
            uint length = (uint)mac.Length;
            var result = SendARP(dest, 0, mac, ref length);
            if (result != 0 || length == 0)
                return null;

            return string.Join(":", mac.Take((int)Math.Min(length, 6u)).Select(b => b.ToString("X2")));
        }
        catch
        {
            return null;
        }
    }

    private static string? TryProcArp(IPAddress ip)
    {
        if (OperatingSystem.IsWindows())
            return null;

        try
        {
            const string path = "/proc/net/arp";
            if (!File.Exists(path))
                return null;

            foreach (var line in File.ReadLines(path).Skip(1))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4 || parts[0] != ip.ToString())
                    continue;
                var mac = parts[3];
                if (mac is not "00:00:00:00:00:00" && mac.Contains(':'))
                    return mac.ToUpperInvariant();
            }
        }
        catch { }
        return null;
    }

    private static string? MacVendor(string mac)
    {
        if (mac.Length < 8)
            return null;
        var prefix = mac[..8];
        return OuiVendors.TryGetValue(prefix, out var vendor) ? vendor : null;
    }

    /// <summary>
    /// Порты, которые сейчас слушают на этом устройстве (TCP listen + UDP bind).
    /// Это не результат внешнего сканирования, а реальные локальные слушатели.
    /// </summary>
    public static IReadOnlyList<LocalPort> GetLocalListeningPorts()
    {
        var aggregates = new Dictionary<(string Protocol, int Port), PortAggregate>();
        try
        {
            var properties = IPGlobalProperties.GetIPGlobalProperties();
            AddLocalPorts(aggregates, "tcp", properties.GetActiveTcpListeners());
            AddLocalPorts(aggregates, "udp", properties.GetActiveUdpListeners());
        }
        catch { }

        return aggregates.Values
            .OrderBy(a => a.Protocol, StringComparer.Ordinal)
            .ThenBy(a => a.Port)
            .Select(a => new LocalPort(
                a.Port, a.Protocol, a.AllInterfaces, a.LoopbackOnly,
                a.Addresses.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()))
            .ToList();
    }

    private sealed class PortAggregate
    {
        public PortAggregate(int port, string protocol)
        {
            Port = port;
            Protocol = protocol;
        }

        public int Port { get; }
        public string Protocol { get; }
        public bool AllInterfaces { get; set; }
        public bool LoopbackOnly { get; set; } = true;
        public HashSet<string> Addresses { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static void AddLocalPorts(
        Dictionary<(string Protocol, int Port), PortAggregate> aggregates,
        string protocol, IPEndPoint[] endpoints)
    {
        foreach (var endpoint in endpoints)
        {
            if (endpoint.Port is <= 0 or > 65535)
                continue;

            if (!aggregates.TryGetValue((protocol, endpoint.Port), out var aggregate))
            {
                aggregate = new PortAggregate(endpoint.Port, protocol);
                aggregates[(protocol, endpoint.Port)] = aggregate;
            }

            var address = endpoint.Address;
            var isAny = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
            var isLoopback = address.Equals(IPAddress.Loopback) ||
                             address.Equals(IPAddress.IPv6Loopback) ||
                             IPAddress.IsLoopback(address);

            if (isAny)
            {
                aggregate.AllInterfaces = true;
                aggregate.LoopbackOnly = false;
            }
            else if (!isLoopback)
            {
                aggregate.LoopbackOnly = false;
            }

            aggregate.Addresses.Add(address.ToString());
        }
    }

    /// <summary>Локальные IPv4-сети этого устройства: адрес, маска, подсеть и готовый диапазон.</summary>
    public static IReadOnlyList<LocalNetwork> GetLocalNetworks()
    {
        var result = new List<LocalNetwork>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var address in ni.GetIPProperties().UnicastAddresses)
                {
                    try
                    {
                        if (address.Address.AddressFamily != AddressFamily.InterNetwork ||
                            IPAddress.IsLoopback(address.Address))
                            continue;

                        var ipBytes = address.Address.GetAddressBytes();
                        // APIPA (169.254.x.x) — сеть без DHCP, сканировать её обычно бессмысленно.
                        if (ipBytes[0] == 169 && ipBytes[1] == 254)
                            continue;

                        var mask = address.IPv4Mask ?? new IPAddress(new byte[] { 255, 255, 255, 0 });
                        var maskBytes = mask.GetAddressBytes();

                        var networkBytes = new byte[4];
                        var broadcastBytes = new byte[4];
                        var prefix = 0;
                        for (var i = 0; i < 4; i++)
                        {
                            networkBytes[i] = (byte)(ipBytes[i] & maskBytes[i]);
                            broadcastBytes[i] = (byte)(ipBytes[i] | (byte)~maskBytes[i]);
                            var m = maskBytes[i];
                            while (m != 0)
                            {
                                prefix += m & 1;
                                m >>= 1;
                            }
                        }

                        var network = new IPAddress(networkBytes);
                        var broadcast = new IPAddress(broadcastBytes);
                        var networkValue = ToUInt(network);
                        var broadcastValue = ToUInt(broadcast);

                        // /32 — один адрес, /31 — оба адреса (point-to-point),
                        // остальные — без network и broadcast.
                        uint firstValue, lastValue;
                        if (prefix == 32)
                        {
                            firstValue = lastValue = networkValue;
                        }
                        else if (prefix == 31)
                        {
                            firstValue = networkValue;
                            lastValue = broadcastValue;
                        }
                        else
                        {
                            firstValue = networkValue + 1;
                            lastValue = broadcastValue - 1;
                        }

                        var count = (long)lastValue - firstValue + 1;
                        if (count <= 0)
                            continue;

                        var first = FromUInt(firstValue);
                        var last = FromUInt(lastValue);
                        var interfaceName = string.IsNullOrWhiteSpace(ni.Name) ? ni.Description : ni.Name;
                        var interfaceDescription = string.IsNullOrWhiteSpace(ni.Description) ? interfaceName : ni.Description;

                        result.Add(new LocalNetwork(
                            address.Address.ToString(), mask.ToString(), prefix,
                            $"{network}/{prefix}", first.ToString(), last.ToString(),
                            (int)Math.Min(count, int.MaxValue),
                            first.ToString(), last.ToString(),
                            interfaceName, interfaceDescription));
                    }
                    catch
                    {
                        // некоторые интерфейсы (VPN, виртуальные адаптеры) могут не отдавать маску
                    }
                }
            }
        }
        catch { }

        return result
            .GroupBy(n => n.Network, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>
    /// Разбирает список диапазонов: «192.168.1.1-254, 192.168.2.0/24, 10.0.0.5».
    /// Дубликаты удаляются, адреса сортируются по возрастанию.
    /// </summary>
    private static bool TryParseRanges(string? text, out List<IPAddress> addresses, out string? error)
    {
        addresses = new List<IPAddress>();
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Укажите диапазон IP, например: 192.168.1.1-254 или 192.168.2.0/24.";
            return false;
        }

        // Позволяем пробелы вокруг дефиса/дроби: «192.168.1.1 - 254» и «192.168.1.0 / 24».
        var normalized = text
            .Replace(" - ", "-")
            .Replace("- ", "-")
            .Replace(" -", "-")
            .Replace(" / ", "/")
            .Replace("/ ", "/")
            .Replace(" /", "/");

        var tokens = normalized.Split(
            new[] { ',', ';', ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var set = new SortedSet<uint>();
        foreach (var token in tokens)
        {
            if (!TryParseRangeToken(token, out var start, out var end, out var tokenError))
            {
                error = tokenError;
                return false;
            }

            var count = (long)end - start + 1;
            if (count > MaxHosts)
            {
                error = $"Слишком большой диапазон «{token}»: {count} адресов. Максимум — {MaxHosts}.";
                return false;
            }

            for (var value = start; ; value++)
            {
                set.Add(value);
                if (set.Count > MaxHosts)
                {
                    error = $"Слишком много адресов — максимум {MaxHosts}.";
                    return false;
                }

                if (value == end)
                    break;
            }
        }

        if (set.Count == 0)
        {
            error = "Диапазон не содержит IP-адресов.";
            return false;
        }

        addresses = set.Select(FromUInt).ToList();
        return true;
    }

    private static bool TryParseRangeToken(string token, out uint start, out uint end, out string? error)
    {
        start = end = 0;
        error = null;

        // CIDR: 192.168.1.0/24
        var slash = token.IndexOf('/');
        if (slash >= 0)
        {
            if (slash == 0 || slash == token.Length - 1 ||
                !TryParseIpv4(token[..slash], out var cidrIp) ||
                !int.TryParse(token[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) ||
                prefix is < 0 or > 32)
            {
                error = $"Не понял подсеть «{token}». Формат: 192.168.1.0/24.";
                return false;
            }

            var value = ToUInt(cidrIp);
            var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
            var network = value & mask;
            var broadcast = network | ~mask;

            if (prefix == 32)
            {
                start = end = network;
            }
            else if (prefix == 31)
            {
                start = network;
                end = broadcast;
            }
            else
            {
                start = network + 1;
                end = broadcast - 1;
            }
            return true;
        }

        var dash = token.IndexOf('-');
        if (dash < 0)
        {
            if (!TryParseIpv4(token, out var single))
            {
                error = $"Не понял IP-адрес «{token}». Пример: 192.168.1.1.";
                return false;
            }

            start = end = ToUInt(single);
            return true;
        }

        if (dash == 0 || dash == token.Length - 1)
        {
            error = $"Не понял диапазон «{token}». Формат: 192.168.1.1-254 или 192.168.1.1-192.168.1.254.";
            return false;
        }

        var left = token[..dash];
        var right = token[(dash + 1)..];
        if (!TryParseIpv4(left, out var startIp))
        {
            error = $"Не понял начало диапазона «{left}».";
            return false;
        }

        IPAddress endIp;
        if (TryParseIpv4(right, out var fullEnd))
        {
            endIp = fullEnd;
        }
        else if (int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var lastOctet) &&
                 lastOctet is >= 0 and <= 255)
        {
            var bytes = startIp.GetAddressBytes();
            bytes[3] = (byte)lastOctet;
            endIp = new IPAddress(bytes);
        }
        else
        {
            error = $"Не понял конец диапазона «{right}». Укажите 1–255 или полный IP.";
            return false;
        }

        var startValue = ToUInt(startIp);
        var endValue = ToUInt(endIp);
        if (startValue > endValue)
            (startValue, endValue) = (endValue, startValue);

        start = startValue;
        end = endValue;
        return true;
    }

    /// <summary>Строгий разбор IPv4: ровно четыре десятичных октета.</summary>
    private static bool TryParseIpv4(string text, out IPAddress ip)
    {
        ip = IPAddress.None;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Trim().Split('.');
        if (parts.Length != 4)
            return false;

        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            if (!byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i]))
                return false;
        }

        ip = new IPAddress(bytes);
        return true;
    }

    private static string BuildRangeSummary(string text, int count)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 120 ? trimmed : $"{count} адресов";
    }

    private static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt(uint value) =>
        new(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });

    private void AddDevice(DeviceResult device)
    {
        lock (_gate)
        {
            if (_seen.Add(device.Ip))
                _devices.Add(device);
        }
    }

    private void Finish(string? error)
    {
        lock (_gate)
        {
            _running = false;
            _error = error;
        }
    }
}
