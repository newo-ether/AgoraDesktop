using System.Runtime.CompilerServices;
using System.Text;

namespace Agora.Providers;

public sealed partial class OpenAiChatClient(HttpClient httpClient)
{
    private readonly HttpClient client = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    public Action<string, System.Text.Json.JsonElement?>? RecordUsage { get; init; }

    public IAsyncEnumerable<ProviderStreamEvent> StreamAsync(OpenAiChatRequest compiledRequest,
        CancellationToken cancellationToken = default) =>
        ObserveAsync(StreamAttemptAsync(compiledRequest, cancellationToken), () => compiledRequest, cancellationToken);

    // Observe the logical request once. Intermediate retry attempts and transport failures do not count.
    private async IAsyncEnumerable<ProviderStreamEvent> ObserveAsync(IAsyncEnumerable<ProviderStreamEvent> events,
        Func<OpenAiChatRequest?> current, [EnumeratorCancellation] CancellationToken token)
    {
        System.Text.Json.JsonElement? usage = null;
        bool answered = false;
        try
        {
            await foreach (var item in events.WithCancellation(token).ConfigureAwait(false))
            {
                if (item is ProviderStreamEvent.Retrying) { answered = false; usage = null; }
                else if (item is not ProviderStreamEvent.Failed { Failure.Kind: ProviderFailureKind.Network }) answered = true;
                if (item is ProviderStreamEvent.Usage update) usage = update.Data;
                yield return item;
            }
        }
        finally
        {
            if (answered && RecordUsage is not null && current() is { } request)
            {
                try
                {
                    var model = request.Payload.TryGetProperty("model", out var name) ? name.GetString() : null;
                    RecordUsage(model ?? request.Protocol.ToString(), usage);
                }
                catch (Exception) { /* Accounting must never replace the outcome of a provider request. */ }
            }
        }
    }

    private async IAsyncEnumerable<ProviderStreamEvent> StreamAttemptAsync(OpenAiChatRequest compiledRequest,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(compiledRequest);
        using var request = compiledRequest.CreateHttpRequest();
        HttpResponseMessage? response = null;
        ProviderFailure? failure = null;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsTransport(error, cancellationToken)) { failure = NetworkFailure(error, opening: true); }
        using var ownedResponse = response;
        cancellationToken.ThrowIfCancellationRequested();
        if (failure is not null) { yield return new ProviderStreamEvent.Failed(failure); yield break; }
        if (!ownedResponse!.IsSuccessStatusCode)
        {
            string body = "";
            try
            {
                await using var errorStream = await ownedResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(errorStream, Encoding.UTF8, true, 1024, leaveOpen: true);
                var characters = new char[65_536];
                var length = 0;
                while (length < characters.Length)
                {
                    var read = await reader.ReadAsync(characters.AsMemory(length), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    length += read;
                }
                body = new string(characters, 0, length);
            }
            catch (Exception error) when (IsTransport(error, cancellationToken)) { failure = NetworkFailure(error); }
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ProviderStreamEvent.Failed(failure ?? ProviderHttpError.Parse((int)ownedResponse.StatusCode, body));
            yield break;
        }
        Stream? bodyStream = null;
        try { bodyStream = await ownedResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (IsTransport(error, cancellationToken)) { failure = NetworkFailure(error); }
        await using var ownedStream = bodyStream;
        cancellationToken.ThrowIfCancellationRequested();
        if (failure is not null) { yield return new ProviderStreamEvent.Failed(failure); yield break; }
        using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var (decoder, framed) = Decode(compiledRequest, ownedStream!, readCancellation.Token);
        await using var events = framed.GetAsyncEnumerator(readCancellation.Token);
        var tailStarted = false;
        while (!decoder.IsClosed)
        {
            bool next = false;
            bool tailExpired = false;
            try { next = await events.MoveNextAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && tailStarted && readCancellation.IsCancellationRequested)
            {
                tailExpired = true;
            }
            catch (InvalidDataException) { failure = new(ProviderFailureKind.Protocol, "The server response could not be read."); }
            catch (Exception error) when (IsTransport(error, cancellationToken)) { failure = NetworkFailure(error); }
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                foreach (var item in decoder.Fail(failure)) yield return item;
                yield break;
            }
            if (tailExpired || !next)
            {
                foreach (var item in decoder.Complete()) yield return item;
                yield break;
            }
            var decoded = decoder.Accept(events.Current.Data);
            if (!tailStarted && !decoder.IsClosed && decoder.HasSemanticTerminal)
            {
                tailStarted = true;
                // One deadline for the optional usage/DONE tail; later events cannot extend it.
                readCancellation.CancelAfter(TimeSpan.FromSeconds(1));
            }
            foreach (var item in decoded) yield return item;
        }
    }

    private static (IProviderStreamDecoder Decoder, IAsyncEnumerable<ServerSentEvent> Frames) Decode(
        OpenAiChatRequest request, Stream stream, CancellationToken token)
    {
        IAsyncEnumerable<ServerSentEvent> Sse() => ServerSentEvents.ReadAsync(stream, cancellationToken: token);
        return request.Protocol switch
        {
            ProviderProtocol.OpenAiChat => (new OpenAiChatStream(request.HasDeepSeekSearch), Sse()),
            ProviderProtocol.OpenAiResponses => (new OpenAiResponsesStream(), Sse()),
            ProviderProtocol.Anthropic => (new AnthropicStream(), Sse()),
            ProviderProtocol.Gemini => (new GeminiStream(request.Payload.GetProperty("model").GetString()!
                .Contains("gemini-3", StringComparison.OrdinalIgnoreCase)), Sse()),
            ProviderProtocol.Ollama => (new OllamaStream(), JsonLines.ReadAsync(stream, token)),
            _ => throw new ArgumentOutOfRangeException(nameof(request.Protocol))
        };
    }

    private static bool IsTransport(Exception error, CancellationToken caller)
        => error is HttpRequestException or IOException || error is OperationCanceledException && !caller.IsCancellationRequested;

    private static ProviderFailure NetworkFailure(Exception error, bool opening = false)
    {
        var causes = new List<Exception>();
        for (Exception? cause = error; cause is not null && !causes.Contains(cause); cause = cause.InnerException) causes.Add(cause);
        bool dns = causes.OfType<HttpRequestException>().Any(e => e.HttpRequestError == HttpRequestError.NameResolutionError) ||
            causes.OfType<System.Net.Sockets.SocketException>().Any(e => e.SocketErrorCode is
                System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData or System.Net.Sockets.SocketError.TryAgain);
        bool knownDetail = causes.Any(cause => cause.Message.Contains("the server response could not be read", StringComparison.OrdinalIgnoreCase));
        bool retry = !dns && (knownDetail || opening && causes.Any(cause => cause is
            OperationCanceledException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException ||
            cause is HttpRequestException request && request.HttpRequestError is
                HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError));
        return new(ProviderFailureKind.Network, "The Provider connection failed.", RetryableTransport: retry);
    }
}
