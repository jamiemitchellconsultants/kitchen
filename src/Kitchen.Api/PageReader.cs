using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kitchen.Api;

/// <summary>
/// Reads each shop's page in a process of its own, because a page can make the HTML parser run for ever, fill the memory or
/// end the process it is in. Whatever it does, only that one reading fails. The process is Kitchen again, in a mode that
/// reads one page from its input and writes the details to its output. It is given nothing else: no settings, secrets or
/// database, and nothing in it uses the network.
/// </summary>
public sealed class PageReader(ILogger<PageReader> log)
{
    /// <summary>What Kitchen is started with to read one page.</summary>
    public const string Mode = "read-page";

    // Names and addresses are short, and each letter can take 6 bytes in JSON.
    private const int MaxAnswer = 64 * 1024;

    private static readonly TimeSpan Allowed = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>How long a page can take, which includes starting the process.</summary>
    internal TimeSpan Time { get; init; } = Allowed;

    /// <summary>What to run, and what to run it with.</summary>
    internal string[] Command { get; init; } = [DotNet, typeof(PageReader).Assembly.Location, Mode];

    /// <summary>Throws a <see cref="PageException"/> when the page couldn't be read.</summary>
    public async Task<ProductDetails> Read(Stream html, Uri address, CancellationToken cancel)
    {
        string why;
        try
        {
            using var late = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            late.CancelAfter(Time);
            var (answer, exit) = await Ask(html, address, late.Token);
            if (!late.IsCancellationRequested && exit == 0 && Checked(answer) is { } details)
                return details with { Url = Validation.IsWebAddress(address.AbsoluteUri) ? address.AbsoluteUri : null };
            why = late.IsCancellationRequested ? "it took too long" : string.Create(CultureInfo.InvariantCulture, $"its process ended with {exit}");
        }
        catch (Exception e)
        {
            why = e.GetType().Name;
        }
        cancel.ThrowIfCancellationRequested();
        // Nothing that came from the page.
        log.LogWarning("A shop's page couldn't be read: {Why}.", why);
        throw PageException.CannotRead();
    }

    /// <summary>
    /// Gives what the process wrote, and the code it ended with. It is killed if it writes too much or is stopped, and that
    /// also ends the reading and writing here. It is always gone when this is done.
    /// </summary>
    private async Task<(byte[] Answer, int Exit)> Ask(Stream html, Uri address, CancellationToken stop)
    {
        using var process = new Process { StartInfo = Start() };
        process.Start();
        try
        {
            await using var stopping = stop.Register(Kill);
            var sending = Send(process.StandardInput.BaseStream, html, address);
            // .NET writes there when it crashes, and would stop if nobody read it.
            var complaints = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
            var answer = await Receive(process.StandardOutput.BaseStream);
            await Task.WhenAll(sending, complaints);
            await process.WaitForExitAsync(CancellationToken.None);
            return (answer, process.ExitCode);
        }
        finally
        {
            Kill();
            await process.WaitForExitAsync(CancellationToken.None);
        }

        async Task<byte[]> Receive(Stream output)
        {
            var answer = new byte[MaxAnswer + 1];
            var length = await output.ReadAtLeastAsync(answer, answer.Length, throwOnEndOfStream: false, CancellationToken.None);
            if (length > MaxAnswer) Kill();
            return answer[..length];
        }

        void Kill()
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It has ended by itself.
            }
        }
    }

    private static async Task Send(Stream input, Stream html, Uri address)
    {
        try
        {
            await using (input)
            {
                using var start = new MemoryStream();
                new BinaryWriter(start).Write(address.AbsoluteUri);
                start.Position = 0;
                await start.CopyToAsync(input);
                await html.CopyToAsync(input);
            }
        }
        catch (IOException)
        {
            // It ended before it had read everything, and how it ended says why.
        }
    }

    private ProcessStartInfo Start()
    {
        var start = new ProcessStartInfo(Command[0], Command[1..])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment.Clear();
        // In hexadecimal. It is enough for a page of 3 MB, and few shops' are over 2 MB. The process takes about 55 MB besides.
        start.Environment["DOTNET_GCHeapHardLimit"] = (64 * 1024 * 1024).ToString("x", CultureInfo.InvariantCulture);
        start.Environment["DOTNET_gcServer"] = "0";
        start.Environment["DOTNET_gcConcurrent"] = "0";
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        // Starts sooner without other languages' rules, which the reading doesn't use.
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
        start.Environment["DOTNET_TieredPGO"] = "0";
        return start;
    }

    // The one that runs this. Kitchen's own program isn't always what was started: in the tests it isn't.
    private static string DotNet => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../../dotnet"));

    /// <summary>Returns null unless the answer is what the reading could give. The address isn't taken from it.</summary>
    private static ProductDetails? Checked(byte[] answer)
    {
        static bool IsSize(int? size) => size is null or (>= 1 and <= 10_000);
        return JsonSerializer.Deserialize<ProductDetails>(answer, Json) is { } found
            && found.Name is null or { Length: > 0 and <= 200 }
            && found.Price is null or (> 0 and <= Validation.MaxPrice)
            && IsSize(found.Width) && IsSize(found.Depth) && IsSize(found.Height)
            && (found.Image is null || Validation.IsWebAddress(found.Image)) ? found : null;
    }

    // ---- In the process that reads the page ----

    /// <summary>Reads one page. Gives the code to end with.</summary>
    public static int Run()
    {
        // In case Kitchen is killed outright, and so can't end this. The timer runs even while the reading doesn't stop.
        using var last = new Timer(_ => Environment.Exit(1), null, Allowed + TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        try
        {
            KeepToItself();
            using var input = new BinaryReader(Console.OpenStandardInput());
            var address = new Uri(input.ReadString());
            var details = ProductReader.ReadPage(input.BaseStream, address);
            using var output = Console.OpenStandardOutput();
            JsonSerializer.Serialize(output, details, Json);
            return 0;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    private static void KeepToItself()
    {
        if (!OperatingSystem.IsLinux()) return;
        // If the container runs out of memory, Linux ends this process and not Kitchen.
        File.WriteAllText("/proc/self/oom_score_adj", "1000");
        // No copy of its memory is written to the disk when it crashes.
        const int dumpable = 4;
        _ = SetProcess(dumpable, 0, 0, 0, 0);
    }

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int SetProcess(int option, nuint value, nuint none1, nuint none2, nuint none3);
}
