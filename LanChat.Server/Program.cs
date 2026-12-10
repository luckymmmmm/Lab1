using System.Text.Json;

namespace LanChat.Server;

/// <summary>Окремий консольний запуск сервера (альтернатива кнопці «Створити сервер» у клієнті).</summary>
internal static class Program
{
    private static async Task Main()
    {
        var settings = ReadSettings();
        var connectionString = Environment.GetEnvironmentVariable("LANCHAT_SQLSERVER")
            ?? settings?.RootElement.GetProperty("ConnectionStrings").GetProperty("Default").GetString();
        var portText = Environment.GetEnvironmentVariable("LANCHAT_PORT");
        var port = int.TryParse(portText, out var fromEnv) ? fromEnv : ReadPort(settings) ?? 5050;

        await using var server = new ChatServer(port, connectionString);
        server.Log += Console.WriteLine;
        try { await server.StartAsync(); }
        catch (Exception ex)
        {
            Console.WriteLine($"Не вдалося запустити сервер: {ex.Message}");
            return;
        }
        var addresses = ChatServer.GetLocalAddresses();
        if (addresses.Count > 0) Console.WriteLine("Адреси для підключення: " + string.Join(", ", addresses.Select(a => $"{a}:{port}")));
        Console.WriteLine("Press Ctrl+C to stop the server.");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try { await Task.Delay(Timeout.Infinite, stop.Token); }
        catch (OperationCanceledException) { }
        settings?.Dispose();
    }

    private static JsonDocument? ReadSettings()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        try { return File.Exists(path) ? JsonDocument.Parse(File.ReadAllText(path)) : null; }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    private static int? ReadPort(JsonDocument? settings) =>
        settings is not null
        && settings.RootElement.TryGetProperty("Server", out var server)
        && server.TryGetProperty("Port", out var port)
        && port.TryGetInt32(out var value) ? value : null;
}
