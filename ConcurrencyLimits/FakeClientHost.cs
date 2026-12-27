using System.Net.Sockets;

namespace ConcurrencyLimits;

/// <summary>
/// The machine making the calls, such as a Lambda. Every open call holds a socket, which uses one file descriptor.
/// The process only has <c>fdLimit</c> of them, and <c>fdReserved</c> are already used by the runtime and the
/// platform. A call that can't get one throws immediately, as .NET does on Linux.
/// </summary>
public sealed class FakeClientHost
{
    public const int DefaultFdLimit = 1024;
    public const int DefaultFdReserved = 100;

    /// <summary>The real process's HTTP timeout. Longer than the slowest normal response, so healthy calls never time out.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _sockets;
    private readonly object _statsLock = new();
    private int _openSockets;
    private int _peakOpenSockets;

    public FakeClientHost(int fdLimit = DefaultFdLimit, int fdReserved = DefaultFdReserved, TimeSpan? timeout = null)
    {
        if (fdReserved >= fdLimit)
        {
            throw new ArgumentException($"Reserved FDs ({fdReserved}) must be fewer than the limit ({fdLimit}).", nameof(fdReserved));
        }

        FdLimit = fdLimit;
        FdReserved = fdReserved;
        Timeout = timeout ?? DefaultTimeout;
        _sockets = new SemaphoreSlim(fdLimit - fdReserved, fdLimit - fdReserved);
    }

    public int FdLimit { get; }
    public int FdReserved { get; }

    /// <summary>How long a call waits for a response before giving up; the socket is closed at that point.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>The most file descriptors in use at once, including the reserved ones.</summary>
    public int PeakFdsInUse
    {
        get { lock (_statsLock) { return FdReserved + _peakOpenSockets; } }
    }

    /// <summary>
    /// Opens a socket, sends the call to <paramref name="endpoint"/> and waits up to <see cref="Timeout"/> for the
    /// response. Returns <see cref="ApiResult.Timeout"/> if none comes in time.
    /// </summary>
    /// <exception cref="SocketException">No file descriptor was free.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<ApiResult> SendAsync(FakeEndpoint endpoint, Guid requestId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Wait(0) checks for and takes a socket in one atomic step, returning false instead of blocking.
        if (!_sockets.Wait(0))
        {
            LogHelper.LogToFile($"ERROR: Out of file descriptors sending {endpoint.Profile.Name} request {requestId:D}");
            EventLog.Write("fd_error", endpoint.Profile.Name, requestId, value: FdsInUse());
            throw new SocketException((int)SocketError.TooManyOpenSockets, "Too many open files");
        }

        int fdsInUse;
        lock (_statsLock)
        {
            _openSockets++;
            _peakOpenSockets = Math.Max(_peakOpenSockets, _openSockets);
            fdsInUse = FdReserved + _openSockets;
        }

        LogHelper.LogToFile($"Sending {endpoint.Profile.Name} request {requestId:D}");
        EventLog.Write("open", endpoint.Profile.Name, requestId, value: fdsInUse);
        var outcome = "Error";
        try
        {
            // Closing the connection, on timeout or cancellation, tells the endpoint to stop working on the call.
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connection.CancelAfter(Timeout);
            ApiResult result;
            try
            {
                result = await endpoint.HandleAsync(requestId, connection.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result = ApiResult.Timeout;
            }

            LogHelper.LogToFile($"Received {endpoint.Profile.Name} response for {requestId:D}: {result}");
            outcome = result.ToString();
            return result;
        }
        catch (OperationCanceledException)
        {
            LogHelper.LogToFile($"Cancelled {endpoint.Profile.Name} request {requestId:D} while in flight");
            outcome = "Cancelled";
            throw;
        }
        finally
        {
            lock (_statsLock)
            {
                _openSockets--;
                fdsInUse = FdReserved + _openSockets;
            }

            _sockets.Release();
            EventLog.Write("close", endpoint.Profile.Name, requestId, value: fdsInUse, detail: outcome);
        }
    }

    private int FdsInUse()
    {
        lock (_statsLock)
        {
            return FdReserved + _openSockets;
        }
    }
}
