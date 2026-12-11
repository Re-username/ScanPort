namespace PortScanner.Models;

/// <summary>Локальная IPv4-сеть устройства (для пресетов и панели «Мои IP»).</summary>
public sealed record LocalNetworkDto(
    string Address, string Mask, int Prefix, string Network,
    string First, string Last, int Count,
    string SuggestedStart, string SuggestedEnd,
    string? InterfaceName, string? InterfaceDescription);

/// <summary>Прослушиваемый локальный порт (TCP listen или UDP bind).</summary>
public sealed record LocalPortDto(
    int Port, string Protocol, bool AllInterfaces,
    bool LoopbackOnly, string[]? Addresses);

public sealed record NetworksResponse(List<LocalNetworkDto>? Networks);

public sealed record LocalPortsResponse(List<LocalPortDto>? Ports);
