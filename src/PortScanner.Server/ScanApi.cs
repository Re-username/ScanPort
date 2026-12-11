using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PortScanner.Server;

/// <summary>
/// HTTP API сканирования на Kestrel (десктопный сервер). Общая логика — в ScanApiCore.
/// </summary>
public static class ScanApi
{
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/scan/start", (ScanService scans, ScanService.ScanRequest req) =>
        {
            var (_, json) = ScanApiCore.Start(scans, req);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        // Параметр all строковый: клиент зовёт как без него, так и с ?all=1,
        // а MiniHttpServer (Android) понимает и «1», и «true». bool в minimal API
        // на «1» отвечает 400 и не принимает отсутствие параметра.
        app.MapGet("/api/scan/status", (ScanService scans, string? all) =>
        {
            var includeClosed = all is "1" or "true" or "True";
            var (_, json) = ScanApiCore.Status(scans, includeClosed);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapPost("/api/scan/cancel", (ScanService scans) =>
        {
            var (_, json) = ScanApiCore.Cancel(scans);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapGet("/api/scan/addresses", () =>
        {
            var (_, json) = ScanApiCore.Addresses();
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapPost("/api/scan/pause", (ScanService scans) =>
        {
            var (_, json) = ScanApiCore.Pause(scans);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        // ---- Обнаружение устройств в сети ----

        app.MapPost("/api/net/start", (NetworkScanService nets, NetworkScanService.NetScanRequest req) =>
        {
            var (_, json) = ScanApiCore.NetStart(nets, req);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapGet("/api/net/status", (NetworkScanService nets) =>
        {
            var (_, json) = ScanApiCore.NetStatus(nets);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapPost("/api/net/cancel", (NetworkScanService nets) =>
        {
            var (_, json) = ScanApiCore.NetCancel(nets);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapPost("/api/net/clear", (NetworkScanService nets) =>
        {
            var (_, json) = ScanApiCore.NetClear(nets);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapPost("/api/net/pause", (NetworkScanService nets) =>
        {
            var (_, json) = ScanApiCore.NetPause(nets);
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapGet("/api/net/networks", () =>
        {
            var (_, json) = ScanApiCore.NetLocal();
            return Results.Content(json, "application/json; charset=utf-8");
        });

        app.MapGet("/api/net/local-ports", () =>
        {
            var (_, json) = ScanApiCore.NetLocalPorts();
            return Results.Content(json, "application/json; charset=utf-8");
        });
    }
}
