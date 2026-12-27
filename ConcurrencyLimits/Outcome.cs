namespace ConcurrencyLimits;

/// <summary>How the requests to one endpoint turned out.</summary>
public class Outcome
{
    public Dictionary<ApiResult, int> Results { get; } = new();
    public Dictionary<string, int> Exceptions { get; } = new();
    public int NeverSubmitted { get; set; }

    /// <summary>Requests whose task was cancelled: dropped by the rate limiter, or abandoned while in flight.</summary>
    public int Cancelled { get; set; }

    /// <summary>
    /// Awaits each task individually so every exception is observed, not just the first one Task.WhenAll would throw.
    /// A null task is a request the dispatcher never submitted.
    /// </summary>
    public static async Task<Outcome> TallyAsync<TResponse>(IEnumerable<Task<TResponse>?> tasks, Func<TResponse, ApiResult> getResult)
    {
        var outcome = new Outcome();
        foreach (var task in tasks)
        {
            if (task is null)
            {
                outcome.NeverSubmitted++;
                continue;
            }

            try
            {
                var result = getResult(await task);
                outcome.Results[result] = outcome.Results.GetValueOrDefault(result) + 1;
            }
            catch (OperationCanceledException)
            {
                outcome.Cancelled++;
            }
            catch (Exception ex)
            {
                var key = $"{ex.GetType().Name}: {ex.Message}";
                outcome.Exceptions[key] = outcome.Exceptions.GetValueOrDefault(key) + 1;
            }
        }
        return outcome;
    }

    public void Print(string name)
    {
        var results = Enum.GetValues<ApiResult>().Select(r => $"{r}={Results.GetValueOrDefault(r)}");
        var cancelled = Cancelled > 0 ? $", cancelled={Cancelled}" : "";
        var neverSubmitted = NeverSubmitted > 0 ? $", NEVER SUBMITTED={NeverSubmitted}" : "";
        LogHelper.Log($"{name}: {string.Join(", ", results)}, threw={Exceptions.Values.Sum()}{cancelled}{neverSubmitted}");
        foreach (var (exception, count) in Exceptions.OrderByDescending(e => e.Value))
        {
            LogHelper.Log($"    {count} x {exception}");
        }
    }
}
