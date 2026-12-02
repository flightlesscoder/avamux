namespace Avamux.Core.Ai;

/// <summary>
/// Another machine whose chat models the avamux harness can talk to (a plugin adds one, see
/// <see cref="AiService.RemoteChats"/>): what it serves, and its OpenAI-compatible chat API, reached the way that machine
/// wants (its own certificate, its own token). A chat on one of its models is a model id <c>remote:&lt;machine&gt;|&lt;model&gt;</c>.
/// Each request may wait its turn in that machine's own queue: avamux only asks.
/// </summary>
public interface IRemoteChatServer
{
    /// <summary>Stable, lower case ("workstation").</summary>
    string Id { get; }
    /// <summary>As people call the machine ("Workstation").</summary>
    string Name { get; }
    /// <summary>Where its API is: <c>/v1/chat/completions</c> is added to it.</summary>
    string BaseUrl { get; }
    /// <summary>The chat models it has now. Errors mean it is not reachable.</summary>
    Task<IReadOnlyList<RemoteChatModel>> ListAsync(CancellationToken ct = default);
    /// <summary>
    /// Sends a request to its API with whatever it needs added (a token), and returns once the answer's headers are in:
    /// a streamed answer is read as it comes, and may be long in coming.
    /// </summary>
    Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default);
}

/// <param name="Id">The model name its API takes.</param>
/// <param name="Context">Its context window in tokens, when known.</param>
/// <param name="Heavy">It takes the whole machine while it answers (anything else it is doing pauses), so each turn may wait.</param>
/// <param name="LlamaCpp">Served by llama.cpp, so it takes llama.cpp's own fields (turning thinking off, the prompt cache).</param>
/// <param name="Images">It can look at pictures.</param>
/// <param name="Bytes">How big its files are, when known (about what it takes of that machine's card).</param>
/// <param name="Description">A line about it.</param>
/// <param name="Loaded">Whether it is loaded there now, when that machine says.</param>
public sealed record RemoteChatModel(string Id, string Name, int? Context = null, bool Heavy = false, bool LlamaCpp = true, bool Images = false,
    long? Bytes = null, string? Description = null, bool? Loaded = null);
