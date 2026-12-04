// dotnet publish -c Release -r win-x64 --self-contained -p:PublishTrimmed=true -p:PublishSingleFile=true (最適化・単一ファイル化)
// dotnet build (とりあえずビルド)

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace MultiRoute;

// アプリケーションの設定を保持するレコード
public sealed record MultiRouteOptions(string Host, int MinTtl = 1, int MaxTtl = 7, int TimeoutMs = 500);

internal static class Program
{
    private const int MinAllowedTtl = 1;
    private const int MaxAllowedTtl = 255;

    public static async Task<int> Main(string[] args)
    {
        // 1. 引数の解析
        if (!TryParseArgs(args, out var options))
        {
            PrintUsage();
            return 1;
        }

        // 2. キャンセルトークンの設定 (Ctrl+C対応)
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            if (!cts.IsCancellationRequested)
            {
                cts.Cancel();
            }
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            // 3. ターゲットのIPアドレス解決
            var targetIp = await ResolveTargetIpAsync(options.Host, cts.Token);
            if (targetIp is null)
            {
                return 1;
            }

            Console.WriteLine("Press Ctrl+C to stop\n");

            // 4. アプリケーションの組み立てと実行
            var engine = new MultiRouteEngine(new PingService(), new ConsoleReporter());
            await engine.RunAsync(targetIp, options, cts.Token);
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static bool TryParseArgs(string[] args, out MultiRouteOptions options)
    {
        options = null!;
        if (args.Length == 0)
        {
            return false;
        }

        string? host = null;
        int minTtl = 1;
        int maxTtl = 7;
        int timeoutMs = 500;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h":
                case "--help":
                    return false;

                case "-t":
                    if (i + 1 >= args.Length || !TryParseTtlRange(args[++i], out minTtl, out maxTtl))
                    {
                        return false;
                    }
                    break;

                case "--timeout":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out timeoutMs) || timeoutMs < 1)
                    {
                        return false;
                    }
                    break;

                default:
                    if (args[i].StartsWith('-') || host is not null)
                    {
                        return false;
                    }
                    host = args[i];
                    break;
            }
        }

        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        options = new MultiRouteOptions(host, minTtl, maxTtl, timeoutMs);
        return true;
    }

    private static bool TryParseTtlRange(string value, out int minTtl, out int maxTtl)
    {
        minTtl = 1;
        maxTtl = 1;

        var parts = value.Split(',');
        if (parts.Length == 1)
        {
            if (!int.TryParse(parts[0], out maxTtl))
            {
                return false;
            }
        }
        else if (parts.Length == 2)
        {
            if (!int.TryParse(parts[0], out minTtl) || !int.TryParse(parts[1], out maxTtl))
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        return minTtl >= MinAllowedTtl && maxTtl <= MaxAllowedTtl && minTtl <= maxTtl;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: multiroute <hostname/ip> [-t <max_ttl> | <min_ttl>,<max_ttl>] [--timeout <ms>]");
        Console.WriteLine("Example: multiroute 1.1.1.1 -t 7 --timeout 500");
        Console.WriteLine("         multiroute 1.1.1.1 -t 3,5");
    }

    private static async Task<IPAddress?> ResolveTargetIpAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            if (IPAddress.TryParse(host, out var ip))
            {
                return ip;
            }

            var hostEntry = await Dns.GetHostEntryAsync(host, cancellationToken);
            var resolvedIp = hostEntry.AddressList.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);

            if (resolvedIp is null)
            {
                Console.WriteLine($"Could not resolve hostname: {host}");
            }
            return resolvedIp;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error resolving hostname: {ex.Message}");
            return null;
        }
    }
}

// Pingの実行を担当するインターフェース
public interface IPingService
{
    Task<string[]> ParallelPingAsync(IPAddress targetIp, int minTtl, int maxTtl, int timeoutMs, CancellationToken cancellationToken);
}

// 実際のPing処理を行うクラス
public sealed class PingService : IPingService
{
    private const int TtlDelayMs = 30; // 1hop ごとの送信オフセット [ms]（ICMP応答の競合回避）
    private static readonly byte[] PingBuffer = new byte[32];

    public async Task<string[]> ParallelPingAsync(IPAddress targetIp, int minTtl, int maxTtl, int timeoutMs, CancellationToken cancellationToken)
    {
        int count = maxTtl - minTtl + 1;
        var results = new string[count];
        var timeout = TimeSpan.FromMilliseconds(timeoutMs);
        using var semaphore = new SemaphoreSlim(Environment.ProcessorCount * 2);

        var tasks = Enumerable.Range(minTtl, count).Select(async ttl =>
        {
            int delayMs = (ttl - minTtl) * TtlDelayMs;
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, cancellationToken);
            }

            await semaphore.WaitAsync(cancellationToken);
            try
            {
                results[ttl - minTtl] = await SendPingWithTtlAsync(targetIp, ttl, timeout, cancellationToken);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
        return results;
    }

    private static async Task<string> SendPingWithTtlAsync(IPAddress targetIp, int ttl, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var ping = new Ping();
            var options = new PingOptions(ttl, dontFragment: true);
            var reply = await ping.SendPingAsync(targetIp, timeout, PingBuffer, options, cancellationToken);

            return reply.Status switch
            {
                IPStatus.Success => reply.Address?.ToString() ?? "*",
                IPStatus.TtlExpired or IPStatus.TimeExceeded => reply.Address?.ToString() ?? "*",
                IPStatus.TimedOut => "!Time Out",
                IPStatus.DestinationHostUnreachable => "!Host Unreach",
                IPStatus.DestinationNetworkUnreachable => "!Net Unreach",
                IPStatus.DestinationProtocolUnreachable => "!Protocol Unreach",
                IPStatus.DestinationPortUnreachable => "!Port Unreach",
                IPStatus.PacketTooBig => "!Frag Too Big",
                _ => "!Unknown Error"
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return "*";
        }
    }
}

// 結果の出力を担当するインターフェース
public interface IReporter
{
    void PrintHeader(int minTtl, int maxTtl);
    void Report(string timestamp, string[] results);
}

// コンソールへの出力を担当するクラス
public sealed class ConsoleReporter : IReporter
{
    private const int ColumnWidth = 15;

    public void PrintHeader(int minTtl, int maxTtl)
    {
        var sb = new StringBuilder();
        sb.Append("Time        |");
        for (int i = minTtl; i <= maxTtl; i++)
        {
            sb.Append($"Hop {i}".PadRight(ColumnWidth)).Append('|');
        }
        Console.WriteLine(sb.ToString());
    }

    public void Report(string timestamp, string[] results)
    {
        var sb = new StringBuilder(timestamp.Length + 1 + results.Length * (ColumnWidth + 1));
        sb.Append(timestamp).Append('|');

        foreach (var raw in results)
        {
            var result = raw ?? "*";
            if (result.Length > ColumnWidth)
            {
                sb.Append(result, 0, ColumnWidth);
            }
            else
            {
                sb.Append(result);
                if (result.Length < ColumnWidth)
                {
                    sb.Append(' ', ColumnWidth - result.Length);
                }
            }
            sb.Append('|');
        }

        Console.WriteLine(sb.ToString());
    }
}

// 全体のフローとループを管理するエンジンクラス
public sealed class MultiRouteEngine(IPingService pingService, IReporter reporter)
{
    public async Task RunAsync(IPAddress targetIp, MultiRouteOptions options, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Starting multiroute to {options.Host} ({targetIp}) with TTL {options.MinTtl} to {options.MaxTtl}");
        reporter.PrintHeader(options.MinTtl, options.MaxTtl);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

        try
        {
            do
            {
                var timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
                var results = await pingService.ParallelPingAsync(targetIp, options.MinTtl, options.MaxTtl, options.TimeoutMs, cancellationToken);
                reporter.Report(timestamp, results);
            } while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("\nMultiroute stopped.");
        }
    }
}
