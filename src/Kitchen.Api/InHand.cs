using System.Threading.RateLimiting;

namespace Kitchen.Api;

/// <summary>
/// Limits how much is in memory at once of what takes up the most: the notes' files and shops' pages. There is a limit for
/// each person, so that nobody can hold up the others, and one for everyone. What doesn't fit waits in turn.
/// </summary>
/// <remarks>
/// It is for a container with at least 512 MB. Two pages' own processes can take about 120 MB each (<see cref="PageReader"/>).
/// .NET keeps Kitchen's memory below 45% of the container's, as Kitchen.Api.csproj says, and the files can have 150 MB of that.
/// </remarks>
public sealed class InHand(IConfiguration settings) : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> uploads = ForEachPerson(2, waiting: 10);
    // The notes page opens its pictures together.
    private readonly PartitionedRateLimiter<Guid> reads = ForEachPerson(4, waiting: 50);
    private readonly PartitionedRateLimiter<Guid> pages = ForEachPerson(1, waiting: MostLinks);

    // In megabytes. One person's share is well below everyone's, so that their big files can't keep others' small ones waiting.
    private readonly PartitionedRateLimiter<Guid> files = ForEachPerson(Share(settings), waiting: 2000);
    private readonly ConcurrencyLimiter allFiles = new(Waiting(settings.GetValue("Limits:FilesInHand", 150), 2000));
    private readonly ConcurrencyLimiter allPages = new(Waiting(2, 20));

    /// <summary>How many links someone can have read in a minute. If they send them all at once, the others wait.</summary>
    public const int MostLinks = 30;

    /// <summary>How long a file waits for its turn.</summary>
    private readonly TimeSpan patience = settings.GetValue("Limits:Wait", TimeSpan.FromSeconds(30));

    /// <summary>How long a file can take to arrive, or to be sent. For 20 MB that is 0.6 Mbit/s, a slow home connection.</summary>
    public TimeSpan FileTime { get; } = settings.GetValue("Limits:FileTime", TimeSpan.FromMinutes(5));

    /// <summary>Returns null when it waited too long, or too many wait already. Dispose of it when the file is out of memory.</summary>
    public Task<IDisposable?> Upload(Guid person, long size, CancellationToken cancel) => File(uploads, person, size, cancel);

    /// <inheritdoc cref="Upload"/>
    public Task<IDisposable?> Read(Guid person, long size, CancellationToken cancel) => File(reads, person, size, cancel);

    /// <summary>For a shop's page. Returns null when it waited too long, or too many wait already.</summary>
    public Task<IDisposable?> Page(Guid person, CancellationToken cancel) =>
        // Longer than for a file, because one person's links are read one after another.
        Take(TimeSpan.FromMinutes(3), cancel, stop => pages.AcquireAsync(person, 1, stop), stop => allPages.AcquireAsync(1, stop));

    public void Dispose()
    {
        foreach (var limit in new IDisposable[] { uploads, reads, pages, files, allFiles, allPages }) limit.Dispose();
    }

    private Task<IDisposable?> File(PartitionedRateLimiter<Guid> own, Guid person, long size, CancellationToken cancel)
    {
        var space = (int)Math.Min(size / (1024 * 1024) + 1, Share(settings));
        return Take(patience, cancel, stop => own.AcquireAsync(person, 1, stop), stop => files.AcquireAsync(person, space, stop),
            stop => allFiles.AcquireAsync(space, stop));
    }

    /// <summary>Waits for each in turn, and gives back those it has if it can't have them all.</summary>
    private static async Task<IDisposable?> Take(
        TimeSpan patience, CancellationToken cancel, params Func<CancellationToken, ValueTask<RateLimitLease>>[] limits)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        late.CancelAfter(patience);
        var taken = new Taken();
        try
        {
            foreach (var limit in limits)
            {
                var lease = await limit(late.Token);
                taken.Add(lease);
                if (lease.IsAcquired) continue;
                taken.Dispose();
                return null;
            }
            return taken;
        }
        catch (OperationCanceledException)
        {
            taken.Dispose();
            cancel.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static int Share(IConfiguration settings) => settings.GetValue("Limits:FilesForEach", 60);

    private static PartitionedRateLimiter<Guid> ForEachPerson(int most, int waiting) =>
        PartitionedRateLimiter.Create<Guid, Guid>(person => RateLimitPartition.GetConcurrencyLimiter(person, _ => Waiting(most, waiting)));

    private static ConcurrencyLimiterOptions Waiting(int most, int waiting) =>
        new() { PermitLimit = most, QueueLimit = waiting, QueueProcessingOrder = QueueProcessingOrder.OldestFirst };

    private sealed class Taken : List<IDisposable>, IDisposable
    {
        public void Dispose()
        {
            foreach (var lease in this) lease.Dispose();
        }
    }
}
