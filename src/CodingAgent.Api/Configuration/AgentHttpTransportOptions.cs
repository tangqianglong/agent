namespace CodingAgent.Api.Configuration;

/// <summary>
/// Fail-closed inbound HTTP transport limits. Production values are deliberately fixed so
/// proxies, Kestrel, middleware, tests, and deployment evidence can share one contract.
/// </summary>
public sealed class AgentHttpTransportOptions
{
    public const string SectionName = "AgentHttpTransport";

    public const long ProductionMaxRequestBodyBytes = 128 * 1024;
    // Bound Kestrel's application request/response pipes independently of body-size
    // enforcement. These are backpressure thresholds, not whole-message allocations.
    public const long ProductionMaxRequestBufferBytes = 128 * 1024;
    public const long ProductionMaxResponseBufferBytes = 64 * 1024;
    public const int ProductionMaxRequestLineSize = 8 * 1024;
    public const int ProductionMaxRequestHeadersTotalSize = 16 * 1024;
    public const int ProductionMaxRequestHeaderCount = 64;
    public const int ProductionHttp2MaxRequestHeaderFieldSize = 16 * 1024;
    public const int ProductionRequestHeadersTimeoutSeconds = 15;
    public const int ProductionKeepAliveTimeoutSeconds = 75;
    public const double ProductionMinRequestBodyDataRateBytesPerSecond = 1024;
    public const int ProductionMinRequestBodyDataRateGracePeriodSeconds = 10;
    // Bound clients that stop draining pending Kestrel writes. Idle time without a pending
    // write is not charged, so authenticated SSE heartbeat gaps retain this protection.
    public const double ProductionMinResponseDataRateBytesPerSecond = 1024;
    public const int ProductionMinResponseDataRateGracePeriodSeconds = 10;
    // In a dedicated-listener topology this is the public-plane budget. Kestrel's
    // process-wide limit is deliberately disabled so public saturation cannot consume
    // management or operator listener capacity.
    public const long ProductionMaxConcurrentConnections = 256;
    public const long ProductionManagementMaxConcurrentConnections = 8;
    public const long ProductionOperatorMaxConcurrentConnections = 32;
    public const long ProductionMaxConcurrentUpgradedConnections = 0;
    public const int ProductionHttp2MaxStreamsPerConnection = 32;
    // Disable peer-controlled HPACK dynamic state and accept only the protocol-minimum
    // frame payload so request decompression memory cannot drift with framework defaults.
    public const int ProductionHttp2HeaderTableSize = 0;
    public const int ProductionHttp2MaxFrameSize = 16 * 1024;
    // A PING after 30 seconds without an inbound frame bounds detection of a dead HTTP/2
    // peer while preserving the 75-second request-free keep-alive budget. Failure to
    // acknowledge the probe closes the connection after a further 20 seconds.
    public const int ProductionHttp2KeepAlivePingDelaySeconds = 30;
    public const int ProductionHttp2KeepAlivePingTimeoutSeconds = 20;
    // A 128 KiB stream window permits one maximum-sized request body without depending on
    // mid-body WINDOW_UPDATE delivery. The 256 KiB connection window admits at most two such
    // bodies before application consumption must return connection-level credit.
    public const int ProductionHttp2InitialConnectionWindowSize = 256 * 1024;
    public const int ProductionHttp2InitialStreamWindowSize = 128 * 1024;
    // Do not inherit framework defaults for server-wide protocol behaviors that can expose
    // compression side channels, block worker threads, or relax request-target validation.
    public const bool ProductionAllowResponseHeaderCompression = false;
    public const bool ProductionAllowSynchronousIo = false;
    public const bool ProductionAllowHostHeaderOverride = false;
    public const bool ProductionAllowAlternateSchemes = false;
    // Bound the socket transport beneath Kestrel's HTTP pipes. The backlog caps pending
    // accepted work per listener; read/write thresholds apply backpressure before an idle or
    // slow peer can consume the framework's much larger defaults. Lazy allocation remains
    // required and inline continuation scheduling remains forbidden.
    public const int ProductionSocketBacklog = 128;
    public const long ProductionSocketMaxReadBufferBytes = 128 * 1024;
    public const long ProductionSocketMaxWriteBufferBytes = 64 * 1024;
    public const bool ProductionSocketWaitForDataBeforeAllocatingBuffer = true;
    public const bool ProductionSocketNoDelay = true;
    public const bool ProductionSocketUnsafePreferInlineScheduling = false;

    public const long MinimumMaxRequestBodyBytes = 1;
    public const long MaximumMaxRequestBodyBytes = 1024 * 1024;
    public const long MinimumMaxRequestBufferBytes = 1;
    public const long MaximumMaxRequestBufferBytes = 1024 * 1024;
    public const long MinimumMaxResponseBufferBytes = 0;
    public const long MaximumMaxResponseBufferBytes = 1024 * 1024;
    public const int MinimumMaxRequestLineSize = 1;
    public const int MaximumMaxRequestLineSize = 64 * 1024;
    public const int MinimumMaxRequestHeadersTotalSize = 1;
    public const int MaximumMaxRequestHeadersTotalSize = 256 * 1024;
    public const int MinimumMaxRequestHeaderCount = 1;
    public const int MaximumMaxRequestHeaderCount = 1024;
    public const int MinimumHttp2MaxRequestHeaderFieldSize = 1;
    public const int MaximumHttp2MaxRequestHeaderFieldSize = 256 * 1024;
    public const int MinimumRequestHeadersTimeoutSeconds = 1;
    public const int MaximumRequestHeadersTimeoutSeconds = 60;
    public const int MinimumKeepAliveTimeoutSeconds = 1;
    public const int MaximumKeepAliveTimeoutSeconds = 300;
    public const double MinimumRequestBodyDataRateBytesPerSecond = 1;
    public const double MaximumRequestBodyDataRateBytesPerSecond = 1024 * 1024;
    public const int MinimumRequestBodyDataRateGracePeriodSeconds = 2;
    public const int MaximumRequestBodyDataRateGracePeriodSeconds = 60;
    public const double MinimumResponseDataRateBytesPerSecond = 1;
    public const double MaximumResponseDataRateBytesPerSecond = 1024 * 1024;
    public const int MinimumResponseDataRateGracePeriodSeconds = 2;
    public const int MaximumResponseDataRateGracePeriodSeconds = 60;
    public const long MinimumMaxConcurrentConnections = 1;
    public const long MaximumMaxConcurrentConnections = 10_000;
    public const long MinimumMaxConcurrentUpgradedConnections = 0;
    public const long MaximumMaxConcurrentUpgradedConnections = 10_000;
    public const int MinimumHttp2MaxStreamsPerConnection = 1;
    public const int MaximumHttp2MaxStreamsPerConnection = 256;
    public const int MinimumHttp2HeaderTableSize = 0;
    public const int MaximumHttp2HeaderTableSize = 64 * 1024;
    public const int MinimumHttp2MaxFrameSize = 16 * 1024;
    public const int MaximumHttp2MaxFrameSize = (16 * 1024 * 1024) - 1;
    public const int MinimumHttp2KeepAlivePingDelaySeconds = 1;
    public const int MaximumHttp2KeepAlivePingDelaySeconds = 300;
    public const int MinimumHttp2KeepAlivePingTimeoutSeconds = 1;
    public const int MaximumHttp2KeepAlivePingTimeoutSeconds = 60;
    public const int MinimumHttp2InitialWindowSize = 65_535;
    public const int MaximumHttp2InitialWindowSize = 16 * 1024 * 1024;
    public const int MinimumSocketBacklog = 1;
    public const int MaximumSocketBacklog = 4_096;
    public const long MinimumSocketBufferBytes = 4 * 1024;
    public const long MaximumSocketBufferBytes = 1024 * 1024;

    public const string RangeValidationMessage =
        "AgentHttpTransport values are outside their supported ranges or violate the request/response-rate, request-buffer/header, connection-limit, HTTP/2 window, or socket-transport relationships.";

    public const string ProductionContractDescription =
        "AgentHttpTransport:MaxRequestBodyBytes=131072, MaxRequestBufferBytes=131072, " +
        "MaxResponseBufferBytes=65536, MaxRequestLineSize=8192, " +
        "MaxRequestHeadersTotalSize=16384, MaxRequestHeaderCount=64, " +
        "Http2MaxRequestHeaderFieldSize=16384, RequestHeadersTimeoutSeconds=15, " +
        "KeepAliveTimeoutSeconds=75, " +
        "MinRequestBodyDataRateBytesPerSecond=1024, " +
        "MinRequestBodyDataRateGracePeriodSeconds=10, " +
        "MinResponseDataRateBytesPerSecond=1024, " +
        "MinResponseDataRateGracePeriodSeconds=10, MaxConcurrentConnections=256, " +
        "ManagementMaxConcurrentConnections=8, OperatorMaxConcurrentConnections=32, " +
        "MaxConcurrentUpgradedConnections=0, Http2MaxStreamsPerConnection=32, " +
        "Http2HeaderTableSize=0, Http2MaxFrameSize=16384, " +
        "Http2KeepAlivePingDelaySeconds=30, Http2KeepAlivePingTimeoutSeconds=20, " +
        "Http2InitialConnectionWindowSize=262144, Http2InitialStreamWindowSize=131072, " +
        "AllowResponseHeaderCompression=false, AllowSynchronousIo=false, " +
        "AllowHostHeaderOverride=false, AllowAlternateSchemes=false, " +
        "SocketBacklog=128, SocketMaxReadBufferBytes=131072, " +
        "SocketMaxWriteBufferBytes=65536, SocketWaitForDataBeforeAllocatingBuffer=true, " +
        "SocketNoDelay=true, and SocketUnsafePreferInlineScheduling=false";

    public long MaxRequestBodyBytes { get; set; } = ProductionMaxRequestBodyBytes;
    public long MaxRequestBufferBytes { get; set; } = ProductionMaxRequestBufferBytes;
    public long MaxResponseBufferBytes { get; set; } = ProductionMaxResponseBufferBytes;
    public int MaxRequestLineSize { get; set; } = ProductionMaxRequestLineSize;
    public int MaxRequestHeadersTotalSize { get; set; } = ProductionMaxRequestHeadersTotalSize;
    public int MaxRequestHeaderCount { get; set; } = ProductionMaxRequestHeaderCount;
    public int Http2MaxRequestHeaderFieldSize { get; set; } =
        ProductionHttp2MaxRequestHeaderFieldSize;
    public int RequestHeadersTimeoutSeconds { get; set; } = ProductionRequestHeadersTimeoutSeconds;
    public int KeepAliveTimeoutSeconds { get; set; } = ProductionKeepAliveTimeoutSeconds;
    public double MinRequestBodyDataRateBytesPerSecond { get; set; } =
        ProductionMinRequestBodyDataRateBytesPerSecond;
    public int MinRequestBodyDataRateGracePeriodSeconds { get; set; } =
        ProductionMinRequestBodyDataRateGracePeriodSeconds;
    public double MinResponseDataRateBytesPerSecond { get; set; } =
        ProductionMinResponseDataRateBytesPerSecond;
    public int MinResponseDataRateGracePeriodSeconds { get; set; } =
        ProductionMinResponseDataRateGracePeriodSeconds;
    public long MaxConcurrentConnections { get; set; } = ProductionMaxConcurrentConnections;
    public long ManagementMaxConcurrentConnections { get; set; } =
        ProductionManagementMaxConcurrentConnections;
    public long OperatorMaxConcurrentConnections { get; set; } =
        ProductionOperatorMaxConcurrentConnections;
    public long MaxConcurrentUpgradedConnections { get; set; } =
        ProductionMaxConcurrentUpgradedConnections;
    public int Http2MaxStreamsPerConnection { get; set; } =
        ProductionHttp2MaxStreamsPerConnection;
    public int Http2HeaderTableSize { get; set; } = ProductionHttp2HeaderTableSize;
    public int Http2MaxFrameSize { get; set; } = ProductionHttp2MaxFrameSize;
    public int Http2KeepAlivePingDelaySeconds { get; set; } =
        ProductionHttp2KeepAlivePingDelaySeconds;
    public int Http2KeepAlivePingTimeoutSeconds { get; set; } =
        ProductionHttp2KeepAlivePingTimeoutSeconds;
    public int Http2InitialConnectionWindowSize { get; set; } =
        ProductionHttp2InitialConnectionWindowSize;
    public int Http2InitialStreamWindowSize { get; set; } =
        ProductionHttp2InitialStreamWindowSize;
    public bool AllowResponseHeaderCompression { get; set; } =
        ProductionAllowResponseHeaderCompression;
    public bool AllowSynchronousIo { get; set; } = ProductionAllowSynchronousIo;
    public bool AllowHostHeaderOverride { get; set; } = ProductionAllowHostHeaderOverride;
    public bool AllowAlternateSchemes { get; set; } = ProductionAllowAlternateSchemes;
    public int SocketBacklog { get; set; } = ProductionSocketBacklog;
    public long SocketMaxReadBufferBytes { get; set; } = ProductionSocketMaxReadBufferBytes;
    public long SocketMaxWriteBufferBytes { get; set; } = ProductionSocketMaxWriteBufferBytes;
    public bool SocketWaitForDataBeforeAllocatingBuffer { get; set; } =
        ProductionSocketWaitForDataBeforeAllocatingBuffer;
    public bool SocketNoDelay { get; set; } = ProductionSocketNoDelay;
    public bool SocketUnsafePreferInlineScheduling { get; set; } =
        ProductionSocketUnsafePreferInlineScheduling;

    public bool HasValidRanges() =>
        IsValidMaxRequestBodyBytes(MaxRequestBodyBytes) &&
        MaxRequestBufferBytes is >= MinimumMaxRequestBufferBytes and
            <= MaximumMaxRequestBufferBytes &&
        MaxResponseBufferBytes is >= MinimumMaxResponseBufferBytes and
            <= MaximumMaxResponseBufferBytes &&
        MaxRequestLineSize is >= MinimumMaxRequestLineSize and <= MaximumMaxRequestLineSize &&
        MaxRequestHeadersTotalSize is >= MinimumMaxRequestHeadersTotalSize and
            <= MaximumMaxRequestHeadersTotalSize &&
        MaxRequestBufferBytes >= MaxRequestLineSize &&
        MaxRequestBufferBytes >= MaxRequestHeadersTotalSize &&
        MaxRequestHeaderCount is >= MinimumMaxRequestHeaderCount and <= MaximumMaxRequestHeaderCount &&
        Http2MaxRequestHeaderFieldSize is >= MinimumHttp2MaxRequestHeaderFieldSize and
            <= MaximumHttp2MaxRequestHeaderFieldSize &&
        RequestHeadersTimeoutSeconds is >= MinimumRequestHeadersTimeoutSeconds and
            <= MaximumRequestHeadersTimeoutSeconds &&
        KeepAliveTimeoutSeconds is >= MinimumKeepAliveTimeoutSeconds and
            <= MaximumKeepAliveTimeoutSeconds &&
        double.IsFinite(MinRequestBodyDataRateBytesPerSecond) &&
        MinRequestBodyDataRateBytesPerSecond is >= MinimumRequestBodyDataRateBytesPerSecond and
            <= MaximumRequestBodyDataRateBytesPerSecond &&
        MinRequestBodyDataRateGracePeriodSeconds is >= MinimumRequestBodyDataRateGracePeriodSeconds and
            <= MaximumRequestBodyDataRateGracePeriodSeconds &&
        double.IsFinite(MinResponseDataRateBytesPerSecond) &&
        MinResponseDataRateBytesPerSecond is >= MinimumResponseDataRateBytesPerSecond and
            <= MaximumResponseDataRateBytesPerSecond &&
        MinResponseDataRateGracePeriodSeconds is >= MinimumResponseDataRateGracePeriodSeconds and
            <= MaximumResponseDataRateGracePeriodSeconds &&
        MaxConcurrentConnections is >= MinimumMaxConcurrentConnections and
            <= MaximumMaxConcurrentConnections &&
        ManagementMaxConcurrentConnections is >= MinimumMaxConcurrentConnections and
            <= MaximumMaxConcurrentConnections &&
        OperatorMaxConcurrentConnections is >= MinimumMaxConcurrentConnections and
            <= MaximumMaxConcurrentConnections &&
        MaxConcurrentUpgradedConnections is >= MinimumMaxConcurrentUpgradedConnections and
            <= MaximumMaxConcurrentUpgradedConnections &&
        MaxConcurrentUpgradedConnections <= MaxConcurrentConnections &&
        Http2MaxStreamsPerConnection is >= MinimumHttp2MaxStreamsPerConnection and
            <= MaximumHttp2MaxStreamsPerConnection &&
        Http2HeaderTableSize is >= MinimumHttp2HeaderTableSize and
            <= MaximumHttp2HeaderTableSize &&
        Http2MaxFrameSize is >= MinimumHttp2MaxFrameSize and <= MaximumHttp2MaxFrameSize &&
        Http2KeepAlivePingDelaySeconds is >= MinimumHttp2KeepAlivePingDelaySeconds and
            <= MaximumHttp2KeepAlivePingDelaySeconds &&
        Http2KeepAlivePingTimeoutSeconds is >= MinimumHttp2KeepAlivePingTimeoutSeconds and
            <= MaximumHttp2KeepAlivePingTimeoutSeconds &&
        Http2InitialConnectionWindowSize is >= MinimumHttp2InitialWindowSize and
            <= MaximumHttp2InitialWindowSize &&
        Http2InitialStreamWindowSize is >= MinimumHttp2InitialWindowSize and
            <= MaximumHttp2InitialWindowSize &&
        Http2InitialStreamWindowSize <= Http2InitialConnectionWindowSize &&
        SocketBacklog is >= MinimumSocketBacklog and <= MaximumSocketBacklog &&
        SocketMaxReadBufferBytes is >= MinimumSocketBufferBytes and <= MaximumSocketBufferBytes &&
        SocketMaxWriteBufferBytes is >= MinimumSocketBufferBytes and <= MaximumSocketBufferBytes &&
        SocketMaxReadBufferBytes >= MaxRequestHeadersTotalSize;

    public bool MatchesProductionContract() =>
        MaxRequestBodyBytes == ProductionMaxRequestBodyBytes &&
        MaxRequestBufferBytes == ProductionMaxRequestBufferBytes &&
        MaxResponseBufferBytes == ProductionMaxResponseBufferBytes &&
        MaxRequestLineSize == ProductionMaxRequestLineSize &&
        MaxRequestHeadersTotalSize == ProductionMaxRequestHeadersTotalSize &&
        MaxRequestHeaderCount == ProductionMaxRequestHeaderCount &&
        Http2MaxRequestHeaderFieldSize == ProductionHttp2MaxRequestHeaderFieldSize &&
        RequestHeadersTimeoutSeconds == ProductionRequestHeadersTimeoutSeconds &&
        KeepAliveTimeoutSeconds == ProductionKeepAliveTimeoutSeconds &&
        MinRequestBodyDataRateBytesPerSecond == ProductionMinRequestBodyDataRateBytesPerSecond &&
        MinRequestBodyDataRateGracePeriodSeconds == ProductionMinRequestBodyDataRateGracePeriodSeconds &&
        MinResponseDataRateBytesPerSecond == ProductionMinResponseDataRateBytesPerSecond &&
        MinResponseDataRateGracePeriodSeconds == ProductionMinResponseDataRateGracePeriodSeconds &&
        MaxConcurrentConnections == ProductionMaxConcurrentConnections &&
        ManagementMaxConcurrentConnections == ProductionManagementMaxConcurrentConnections &&
        OperatorMaxConcurrentConnections == ProductionOperatorMaxConcurrentConnections &&
        MaxConcurrentUpgradedConnections == ProductionMaxConcurrentUpgradedConnections &&
        Http2MaxStreamsPerConnection == ProductionHttp2MaxStreamsPerConnection &&
        Http2HeaderTableSize == ProductionHttp2HeaderTableSize &&
        Http2MaxFrameSize == ProductionHttp2MaxFrameSize &&
        Http2KeepAlivePingDelaySeconds == ProductionHttp2KeepAlivePingDelaySeconds &&
        Http2KeepAlivePingTimeoutSeconds == ProductionHttp2KeepAlivePingTimeoutSeconds &&
        Http2InitialConnectionWindowSize == ProductionHttp2InitialConnectionWindowSize &&
        Http2InitialStreamWindowSize == ProductionHttp2InitialStreamWindowSize &&
        AllowResponseHeaderCompression == ProductionAllowResponseHeaderCompression &&
        AllowSynchronousIo == ProductionAllowSynchronousIo &&
        AllowHostHeaderOverride == ProductionAllowHostHeaderOverride &&
        AllowAlternateSchemes == ProductionAllowAlternateSchemes &&
        SocketBacklog == ProductionSocketBacklog &&
        SocketMaxReadBufferBytes == ProductionSocketMaxReadBufferBytes &&
        SocketMaxWriteBufferBytes == ProductionSocketMaxWriteBufferBytes &&
        SocketWaitForDataBeforeAllocatingBuffer == ProductionSocketWaitForDataBeforeAllocatingBuffer &&
        SocketNoDelay == ProductionSocketNoDelay &&
        SocketUnsafePreferInlineScheduling == ProductionSocketUnsafePreferInlineScheduling;

    public static bool IsValidMaxRequestBodyBytes(long value) =>
        value is >= MinimumMaxRequestBodyBytes and <= MaximumMaxRequestBodyBytes;
}
