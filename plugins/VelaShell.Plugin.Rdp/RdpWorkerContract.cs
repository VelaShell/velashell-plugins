using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using VelaShell.PluginSdk.Network;
using VelaShell.Rdp;
using VelaShell.Rdp.Pdu;
using VelaShell.Rdp.Wire;

namespace VelaShell.Plugin.Rdp;

internal delegate Task<IRdpSession> RdpConnectOperation(RdpClientOptions options, AutoReconnectCookie? cookie,
    RdpServerRedirectionException? redirection, CancellationToken cancellationToken);

internal static class RdpWorkerJson
{
    internal static readonly JsonSerializerOptions Options = CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(static info =>
        {
            for (int i = info.Properties.Count - 1; i >= 0; i--)
            {
                if (typeof(Delegate).IsAssignableFrom(info.Properties[i].PropertyType)) { info.Properties.RemoveAt(i); }
            }
        });
        return new() { TypeInfoResolver = resolver, Converters = { new MonitorLayoutConverter() } };
    }
    private sealed class MonitorLayoutConverter : JsonConverter<RdpMonitorLayout>
    {
        public override RdpMonitorLayout Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return new(document.RootElement.GetProperty("Monitors").Deserialize<RdpMonitor[]>(options)
                ?? throw new JsonException("Missing RDP monitor layout."));
        }
        public override void Write(Utf8JsonWriter writer, RdpMonitorLayout value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("Monitors");
            JsonSerializer.Serialize(writer, value.Monitors, options);
            writer.WriteEndObject();
        }
    }
    internal static JsonElement Encode<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
    internal static T Decode<T>(JsonElement? value) => value is { } json
        ? json.Deserialize<T>(Options) ?? throw new InvalidDataException("Missing RDP worker payload.")
        : throw new InvalidDataException("Missing RDP worker payload.");
    internal static AutoReconnectCookie? Cookie(byte[]? data)
    {
        if (data is null) { return null; }
        var reader = new ByteReader(data);
        return AutoReconnectCookie.Parse(ref reader);
    }
}

internal sealed record RdpWorkerOpen(string Id, string ControlPipe, string FramePipe, byte[] Token);
internal sealed record RdpWorkerConnect(JsonElement Options, byte[]? Cookie, ServerRedirection? Redirection)
{
    public override string ToString() => nameof(RdpWorkerConnect);
}
internal sealed record RdpWorkerReply(JsonElement? Value = null, RdpWorkerFailure? Failure = null);
internal sealed record RdpWorkerEvent(string Kind, JsonElement Value);
internal sealed record RdpWorkerEnd(RdpWorkerState State, RdpWorkerFailure? Failure);
internal sealed record RdpWorkerPointer(RdpPointerKind Kind, int Width, int Height, int HotspotX, int HotspotY, byte[] Bgra);
internal sealed record RdpWorkerWindows(bool IsRemoteApp, uint Active, IReadOnlyList<RemoteAppWindow> Windows);
internal sealed record RdpWorkerDial(string Host, int Port);
internal sealed record RdpWorkerDialResult(string Pipe, byte[] Token, bool ViaProxy, string? Address, int Port);

internal sealed record RdpWorkerState(RdpSecurity Security = RdpSecurity.Auto, string? SmartCardUnavailable = null,
    string? RedirectedTo = null, RdpWorkerFailure? TlsFallbackCause = null, RdpWorkerFailure? NlaRefusal = null,
    byte[]? Cookie = null, bool ReachedLogon = false, uint? LogonInfoType = null, bool SupportsClipboardLock = false)
{
    internal static RdpWorkerState From(IRdpSession session) => session switch
    {
        RdpWorkerSession worker => worker.State,
        RdpManagedSession managed => new(managed.Security, managed.SmartCardUnavailable, managed.RedirectedTo,
            RdpWorkerFailure.From(managed.TlsFallbackCause), RdpWorkerFailure.From(managed.NlaRefusal),
            managed.AutoReconnectCookie?.Export(), managed.ReachedLogon, managed.LogonInfoType, managed.SupportsClipboardLock),
        _ => new(SupportsClipboardLock: session.SupportsClipboardLock)
    };
    public override string ToString() => nameof(RdpWorkerState);
}

internal sealed record RdpWorkerFailure(string Kind, string Message, RdpWorkerFailure? Inner = null,
    uint? Code = null, byte[]? Pem = null, bool Flag = false, bool RevocationUnknown = false,
    RdpConnectStage Stage = default, SslProtocols? Tls = null, string? Trace = null, string? Auth = null,
    ServerRedirection? Redirection = null)
{
    internal static RdpWorkerFailure? From(Exception? error) => error is null ? null : new(error.GetType().Name, error.Message,
        From(error.InnerException), error switch
        {
            RdpDisconnectException e => e.ErrorInfo,
            RdpAuthenticationException e => e.Status,
            RdpNlaRefusedException e => e.Status,
            RdpNegotiationFailureException e => e.Code,
            _ => null
        }, (error as RdpCertificateRejectedException)?.Pem,
        error is RdpCertificateRejectedException { PinMismatch: true } or RdpNlaRefusedException { ServerRequiresNla: true },
        error is RdpCertificateRejectedException { RevocationUnknown: true },
        (error as RdpConnectionException)?.Stage ?? default,
        (error as RdpConnectionException)?.TlsProtocol, (error as RdpConnectionException)?.TlsTrace ?? (error as RdpNlaRefusedException)?.TlsTrace,
        (error as RdpNlaRefusedException)?.Auth, (error as RdpServerRedirectionException)?.Redirection);

    internal Exception Restore()
    {
        Exception? inner = Inner?.Restore();
        return Kind switch
        {
            nameof(RdpDisconnectException) => new RdpDisconnectException(Code ?? 0),
            nameof(RdpConnectionLostException) => new RdpConnectionLostException(inner ?? new IOException(Message)),
            nameof(RdpProtocolException) => new RdpProtocolException(Message),
            nameof(NetworkProxyException) => new NetworkProxyException(Message, inner),
            nameof(RdpAuthenticationException) => new RdpAuthenticationException(Message, Code),
            nameof(RdpNlaRefusedException) => new RdpNlaRefusedException(Code, inner, Trace, Flag, Auth),
            nameof(RdpNlaUnavailableException) => new RdpNlaUnavailableException(),
            nameof(RdpNegotiationFailureException) => new RdpNegotiationFailureException(Code ?? 0),
            nameof(RdpConnectionException) => new RdpConnectionException(Stage, inner ?? new IOException(Message), Tls, Trace),
            nameof(RdpCertificateRejectedException) => new RdpCertificateRejectedException(Pem ?? [], inner ?? new AuthenticationException(Message), Flag) { RevocationUnknown = RevocationUnknown },
            nameof(RdpServerRedirectionException) when Redirection is { } redirection => new RdpServerRedirectionException(redirection),
            nameof(OperationCanceledException) => new OperationCanceledException(Message),
            nameof(TimeoutException) => new TimeoutException(Message),
            _ => new IOException(Message, inner)
        };
    }
}
