using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Keydral.CLI.Tests;

/// <summary>
/// A local HTTP server that gives every request the same answer and records the requests.
/// </summary>
internal sealed class StubServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly List<(string Path, string Body)> _requests = [];

    public StubServer(HttpStatusCode statusCode, string body = "", Func<string, Task>? onRequest = null)
    {
        Url = $"http://localhost:{GetFreePort()}";
        _listener.Prefixes.Add($"{Url}/");
        _listener.Start();
        _ = ServeAsync(statusCode, body, onRequest);
    }

    public string Url { get; }

    /// <summary>
    /// The Location header of every answer.
    /// </summary>
    public string? RedirectLocation { get; init; }

    public IReadOnlyList<(string Path, string Body)> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToArray();
            }
        }
    }

    public void Dispose() => _listener.Close();

    private async Task ServeAsync(HttpStatusCode statusCode, string body, Func<string, Task>? onRequest)
    {
        try
        {
            while (true)
            {
                var context = await _listener.GetContextAsync();
                using var reader = new StreamReader(context.Request.InputStream);
                var requestBody = await reader.ReadToEndAsync();
                lock (_requests)
                {
                    _requests.Add((context.Request.Url!.AbsolutePath, requestBody));
                }

                if (onRequest is not null)
                    await onRequest(context.Request.Url!.AbsolutePath);

                context.Response.StatusCode = (int)statusCode;
                if (RedirectLocation is not null)
                    context.Response.RedirectLocation = RedirectLocation;

                context.Response.ContentType = "application/json";
                context.Response.Close(Encoding.UTF8.GetBytes(body), willBlock: true);
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            // The listener was closed.
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
