using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

namespace SpaceBattle.Server;

internal sealed record MigrationPeer(Uri Address, Uri AgentAddress, string Token);

internal sealed class MigrationOptions
{
    internal const int LocalIdBits = 20;
    internal const int MaxNodeId = int.MaxValue >> LocalIdBits;
    internal int Node { get; }
    internal string Directory { get; }
    internal string ManagementToken { get; }
    internal TimeSpan PeerTimeout { get; }
    internal Dictionary<int, MigrationPeer> Peers { get; }

    internal MigrationOptions(IConfiguration settings)
    {
        Directory = settings["DataDirectory"] ?? throw new InvalidOperationException("DataDirectory is required.");
        Node = settings.GetValue("NodeId", -1);
        ArgumentOutOfRangeException.ThrowIfNegative(Node);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Node, MaxNodeId);
        ManagementToken = ReadToken(settings, "ManagementToken");
        PeerTimeout = TimeSpan.FromMilliseconds(settings.GetValue("PeerTimeoutMs", 2000));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PeerTimeout, TimeSpan.Zero);

        Peers = new();
        foreach (var section in settings.GetSection("Peers").GetChildren())
        {
            if (!int.TryParse(section.Key, out var peer) || peer < 0 || peer > MaxNodeId || peer == Node)
                throw new InvalidOperationException("Invalid peer node ID.");
            var address = ReadOrigin(section["Address"]);
            var agentAddress = section["AgentAddress"] is { } publicAddress ? ReadOrigin(publicAddress) : address;
            Peers.Add(peer, new MigrationPeer(address, agentAddress, ReadToken(section, "Token")));
        }
    }

    private static Uri ReadOrigin(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var origin) || origin.Scheme is not ("http" or "https") ||
            origin.AbsolutePath != "/" || origin.UserInfo.Length != 0 || origin.Fragment.Length != 0 || origin.Query.Length != 0)
            throw new InvalidOperationException("A peer address must be an HTTP(S) origin.");
        return origin;
    }

    internal static bool Authorizes(HttpContext context, string token) =>
        AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header) &&
        header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && header.Parameter is { } secret &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(token));

    private static string ReadToken(IConfiguration settings, string key) =>
        settings[key] is { Length: >= 32 } value ? value :
            throw new InvalidOperationException($"Configure {key} with at least 32 characters.");
}

internal sealed class MigrationTransport(MigrationOptions options) : IDisposable
{
    private readonly HttpClient client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    }) { Timeout = options.PeerTimeout };

    internal async Task<MigrationResult?> SendAsync(string operation, TransferTicket ticket, object? offer = null)
    {
        var peer = options.Peers[ticket.Target];
        var path = $"/internal/transfers/{ticket.BattleId}/{ticket.TransferId:D}/{operation}";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(peer.Address, path))
        {
            Content = JsonContent.Create(offer ?? ticket, options: BattleStore.Json)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.Token);
        request.Headers.Add("X-SpaceBattle-Node", options.Node.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound && operation == "status")
            return null;
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<MigrationResult>(BattleStore.Json).ConfigureAwait(false);
        if (result?.Ticket != ticket)
            throw new InvalidDataException("Transfer response does not match the ticket.");
        return result;
    }

    public void Dispose() => client.Dispose();
}
