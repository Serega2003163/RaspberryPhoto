using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RaspberryPhoto.Services
{
    public sealed class MobileInternetService
    {
        public Task UpAsync(CancellationToken ct = default) =>
            RunAsync("bash", "-lc \"sudo pon sim868\"", ct);

        public Task DownAsync(CancellationToken ct = default) =>
            RunAsync("bash", "-lc \"sudo poff sim868\"", ct);

        private static async Task RunAsync(string file, string args, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync(ct);
        }
    }
}
