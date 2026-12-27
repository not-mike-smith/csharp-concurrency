namespace ConcurrencyLimits;

public enum SystemTemperature : byte
{
    Cool = 0,
    Warm = 1,
    Hot = 2,
}

public struct RateLimitingResult<TResponse>
{
    public required Task<TResponse> Task {get; init;}
    public required SystemTemperature Temperature {get; init;}
}

public enum ApiResult : byte
{
    Ok = 0,
    Timeout = 1,
    Over400 = 2,
    ServerError = 3,
}

public class Method1Request
{
    public Guid Id {get;} = Guid.NewGuid();
}

public class Method1Response
{
    public required ApiResult Result {get; init;}
    public bool IsSuccess => Result == ApiResult.Ok;
}

public class Method2Request
{
    public Guid Id {get;} = Guid.NewGuid();
}

public class Method2Response
{
    public required ApiResult Result {get; init;}
    public bool IsSuccess => Result == ApiResult.Ok;
    public string? Value {get; init;}
}

public class FakeApiService
{
    public const int DefaultMaxNumberConnections = 100;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _availableConnections;
    private readonly object _statsLock = new();
    private int _concurrentCalls;
    private int _peakConcurrentCalls;

    public FakeApiService(int maxNumberConnections = DefaultMaxNumberConnections, TimeSpan? timeout = null)
    {
        MaxNumberConnections = maxNumberConnections;
        Timeout = timeout ?? DefaultTimeout;
        _availableConnections = new SemaphoreSlim(maxNumberConnections, maxNumberConnections);
    }

    public int MaxNumberConnections { get; }

    /// <summary>How long a caller waits for a response before giving up; the connection is freed at that point.</summary>
    public TimeSpan Timeout { get; }

    public int PeakConcurrentCalls
    {
        get { lock (_statsLock) { return _peakConcurrentCalls; } }
    }

    private static void Log(string log)
    {
        LogHelper.LogToFile(log);
    }

    private async Task<ApiResult> FakeApiCall(Guid requestId)
    {
        // Wait(0) checks for and takes a connection in one atomic step, returning false instead of blocking.
        if (!_availableConnections.Wait(0))
        {
            Log("ERROR: Ran out of connections");
            throw new InvalidOperationException("Ran out of connections!");
        }

        lock (_statsLock)
        {
            _concurrentCalls++;
            _peakConcurrentCalls = Math.Max(_peakConcurrentCalls, _concurrentCalls);
        }

        try
        {
            // WaitAsync gives up on the delay (throwing TimeoutException) if it runs past the timeout,
            // the same way a real client stops waiting on a slow response.
            await Task.Delay(LatencyCurve.Next()).WaitAsync(Timeout);
            return requestId.ToString().EndsWith("00") ? ApiResult.Over400 : ApiResult.Ok; // ~0.4% fail
        }
        catch (TimeoutException)
        {
            return ApiResult.Timeout;
        }
        finally
        {
            lock (_statsLock)
            {
                _concurrentCalls--;
            }

            _availableConnections.Release();
        }
    }

    public async Task<Method1Response> Method1(Method1Request request)
    {
        Log($"Sending Method1 request {request.Id:D}");
        var result = await FakeApiCall(request.Id);
        Log($"Received Method1 response for {request.Id:D}: {result}");
        return new Method1Response
        {
            Result = result
        };
    }

    public async Task<Method2Response> Method2(Method2Request request)
    {
        Log($"Sending Method2 request {request.Id:D}");
        var result = await FakeApiCall(request.Id);
        Log($"Received Method2 response for {request.Id:D}: {result}");
        return new Method2Response
        {
            Result = result,
            Value = result == ApiResult.Ok ? request.Id.ToString("D") : null
        };
    }
}