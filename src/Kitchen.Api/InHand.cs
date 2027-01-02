using System.Threading.RateLimiting;

namespace Kitchen.Api;

/// <summary>
/// Limits how much is in memory at once of what takes up the most: the notes' files and shops' pages. There is a limit for
/// each person, so that nobody can hold up the others, and one for everyone. What doesn't fit waits in turn.
/// </summary>
/// <remarks>
/// It is for a container with 512 MB, where .NET keeps its memory below 384 MB. Files can have 150 MB of that, and two pages
/// about 100 MB each at their worst.
/// </remarks>
public sealed class InHand(IConfiguration settings) : IDisposable
{
    private const int Megabyte = 1024 * 1024;

    private readonly PartitionedRateLimiter<Guid> uploads = ForEachPerson(2, waiting: 10);
    // The notes page opens its pictures together.
    private readonly PartitionedRateLimiter<Guid> reads = ForEachPerson(4, waiting: 50);
    private readonly PartitionedRateLimiter<Guid> pages = ForEachPerson(1, waiting: 10);

    /// <summary>In megabytes.</summary>
    private readonly ConcurrencyLimiter allFiles = new(Waiting(MostFiles(settings), 2000));
    private readonly ConcurrencyLimiter allPages = new(Waiting(2, 20));

    /// <summary>How long something waits for its turn.</summary>
    private readonly TimeSpan patience = settings.GetValue("Limits:Wait", TimeSpan.FromSeconds(30));

    /// <summary>How long a file can take to arrive, or to be sent. For 20 MB that is 0.6 Mbit/s, a slow home connection.</summary>
    public TimeSpan FileTime { get; } = settings.GetValue("Limits:FileTime", TimeSpan.FromMinutes(5));

    /// <summary>Returns null when it waited too long, or too many wait already. Dispose of it when the file is out of memory.</summary>
    public Task<IDisposable?> Upload(Guid person, long size, CancellationToken cancel) =>
        // The last time that the space for a file grows, what has come so far is there twice.
        Take(uploads, person, allFiles, Megabytes(size + size / 4), cancel);

    /// <inheritdoc cref="Upload"/>
    public Task<IDisposable?> Read(Guid person, long size, CancellationToken cancel) => Take(reads, person, allFiles, Megabytes(size), cancel);

    /// <summary>For a shop's page. Returns null when it waited too long, or too many wait already.</summary>
    public Task<IDisposable?> Page(Guid person, CancellationToken cancel) => Take(pages, person, allPages, 1, cancel);

    public void Dispose()
    {
        foreach (var limit in new IDisposable[] { uploads, reads, pages, allFiles, allPages }) limit.Dispose();
    }

    private async Task<IDisposable?> Take(
        PartitionedRateLimiter<Guid> own, Guid person, ConcurrencyLimiter everyone, int space, CancellationToken cancel)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        late.CancelAfter(patience);
        RateLimitLease? turn = null, place = null;
        try
        {
            turn = await own.AcquireAsync(person, 1, late.Token);
            if (turn.IsAcquired) place = await everyone.AcquireAsync(space, late.Token);
            if (place is { IsAcquired: true }) return new Both(turn, place);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // It waited too long.
        }
        finally
        {
            if (place is not { IsAcquired: true }) turn?.Dispose();
        }
        return null;
    }

    private int Megabytes(long bytes) => (int)Math.Min(bytes / Megabyte + 1, MostFiles(settings));

    private static int MostFiles(IConfiguration settings) => settings.GetValue("Limits:FilesInHand", 150);

    private static PartitionedRateLimiter<Guid> ForEachPerson(int most, int waiting) =>
        PartitionedRateLimiter.Create<Guid, Guid>(person => RateLimitPartition.GetConcurrencyLimiter(person, _ => Waiting(most, waiting)));

    private static ConcurrencyLimiterOptions Waiting(int most, int waiting) =>
        new() { PermitLimit = most, QueueLimit = waiting, QueueProcessingOrder = QueueProcessingOrder.OldestFirst };

    private sealed class Both(IDisposable turn, IDisposable place) : IDisposable
    {
        public void Dispose()
        {
            place.Dispose();
            turn.Dispose();
        }
    }
}
