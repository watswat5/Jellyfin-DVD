using DvdMenus.Convert.Analysis;

namespace DvdMenus.Convert.Pipeline;

/// <summary>
/// Runs title jobs with up to <c>jobs</c> at once, longest title first (so the long one does not
/// start last and leave the other slots idle). The first failure cancels the rest; cancelling kills
/// ffmpeg (through the token) and leaves the work folder for a resume.
/// </summary>
public static class JobRunner
{
    /// <summary>Runs <paramref name="run"/> for every title; results are in the order of <paramref name="titles"/>.</summary>
    public static async Task<IReadOnlyList<T>> RunAsync<T>(
        IReadOnlyList<PlannedTitle> titles,
        int jobs,
        Func<PlannedTitle, CancellationToken, Task<T>> run,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(run);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(Math.Max(1, jobs));
        var results = new T[titles.Count];
        var order = Order(titles);
        Exception? failure = null;

        var tasks = order.Select(async i =>
        {
            await gate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                results[i] = await run(titles[i], linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (ex is not OperationCanceledException)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                }

                await linked.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception) when (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return results;
    }

    /// <summary>Indexes of the titles, longest first (stable for equal lengths).</summary>
    internal static List<int> Order(IReadOnlyList<PlannedTitle> titles) =>
        Enumerable.Range(0, titles.Count).OrderByDescending(i => titles[i].Duration).ThenBy(i => i).ToList();
}
