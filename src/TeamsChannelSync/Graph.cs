using System.Text.Json.Nodes;
using M365Graph;

namespace TeamsChannelSync;

/// <summary>The few Graph calls this tool makes, so tests can give it recorded replies instead.</summary>
public interface IGraph
{
    /// <summary>One GET (a relative URL such as "/teams/..."), as JSON.</summary>
    JsonObject Get(string url, IReadOnlyList<string> scopes);

    /// <summary>Every item across @odata.nextLink pages.</summary>
    IEnumerable<JsonNode?> Pages(string url, IReadOnlyList<string> scopes);

    /// <summary>Make sure there's a token for these scopes (sign-in).</summary>
    void Token(IReadOnlyList<string> scopes);

    /// <summary>A failed sign-in or a refused call, by kind (2.5.1): not consented, needs an admin, the sign-in
    /// expired, or refused by Graph, with the fix. Null when it's something else.</summary>
    PermissionProblem? Explain(Exception error, IReadOnlyList<string> scopes) =>
        PermissionProblems.Classify(error, scopes, M365GraphClient.Context(scopes));

    /// <summary>What's missing of these scopes in the sign-in, with the fix; null when it holds them all (2.5.1).</summary>
    PermissionProblem? Missing(IReadOnlyList<string> scopes) => null;
}

/// <summary>Graph through M365Graph (background-tools-lib): the shared token cache, no browser when nobody's there,
/// retries, IPv4 first. Synchronous, as the Python tool was: one call at a time, from one thread.</summary>
public sealed class M365GraphClient(GraphClient client) : IGraph
{
    public const string SignInHint = "At a console, run: teams-channel-sync sign-in";

    /// <summary>The scopes `channels` uses, which users can usually approve themselves.</summary>
    public static readonly string[] ChannelsScopes = ["Team.ReadBasic.All", "Channel.ReadBasic.All"];

    /// <summary>What a permission is for, for its message and an IT request (2.5.1).</summary>
    public static PermissionContext Context(IReadOnlyList<string> scopes) => new("teams-channel-sync")
    {
        Feature = scopes.Any(ChannelsScopes.Contains) ? "channels: listing your teams and channels" : "reading the channels' posts",
    };

    /// <summary>client(config, interactive): the settings' sign-in, and a browser only when interactive says so
    /// (null: only if someone is at the console).</summary>
    public static M365GraphClient For(Config config, bool? interactive, Action<string>? log = null)
    {
        var options = new GraphClientOptions
        {
            Tenant = config.Tenant,
            LoginHint = config.LoginHint,
            Scopes = Config.Scopes,
            Interactive = interactive,
            SignInHint = SignInHint,
            Log = log,
        };
        if (config.MsalCache is not null)
            options = options with { CachePath = config.MsalCache };
        return new M365GraphClient(new GraphClient(options));
    }

    public JsonObject Get(string url, IReadOnlyList<string> scopes) =>
        client.GetAsync(url, scopes).GetAwaiter().GetResult();

    public IEnumerable<JsonNode?> Pages(string url, IReadOnlyList<string> scopes) =>
        client.PagesAsync(url, scopes).ToBlockingEnumerable();

    public void Token(IReadOnlyList<string> scopes) => client.TokenAsync(scopes).GetAwaiter().GetResult();

    public PermissionProblem? Explain(Exception error, IReadOnlyList<string> scopes) => client.Explain(error, scopes, Context(scopes));

    public PermissionProblem? Missing(IReadOnlyList<string> scopes) => client.ExplainMissing(scopes, Context(scopes));
}
