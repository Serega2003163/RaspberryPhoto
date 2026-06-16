using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace RaspberryPhoto.Services
{
    public sealed class MobileInternetService
    {
        private readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

        public async Task UpAsync(CancellationToken ct = default)
        {
            var result = await RunAsync("sudo", "pon sim868", ct);
            if (result.ExitCode != 0)
                throw new Exception($"pon failed (exit {result.ExitCode}): {result.Error}");
        }

        public async Task DownAsync(CancellationToken ct = default)
        {
            var result = await RunAsync("sudo", "poff sim868", ct);
            if (result.ExitCode != 0)
                throw new Exception($"poff failed (exit {result.ExitCode}): {result.Error}");
        }

        private async Task<(int ExitCode, string Output, string Error)> RunAsync(
            string file, string args, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var p = new Process { StartInfo = psi };
            p.Start();

            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);

            try
            {
                await p.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"Process {file} {args} timed out after {_timeout.TotalSeconds}s");
            }

            var output = await outTask;
            var error = await errTask;

            return (p.ExitCode, output, error);
        }
    }
}