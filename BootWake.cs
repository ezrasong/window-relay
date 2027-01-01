using System.Diagnostics;
using System.Security.Principal;

namespace WindowRelay;

// Only the one-time Task Scheduler registration needs elevation. The boot
// action runs as Local Service and never executes files from the app folder.
internal static class BootWake
{
    internal static string Script(string adapter, string target)
    {
        string mac = WakeLan.Normalize(target);
        if (!Guid.TryParse(adapter, out Guid id) || mac == "") throw new ArgumentException("Choose a wired adapter and a valid MAC address.");
        string bytes = string.Join(",", WakeLan.Packet(mac));
        return $$"""
            $ErrorActionPreference = 'Stop'
            $packet = [byte[]]@({{bytes}})
            for ($attempt=0; $attempt -lt 30; $attempt++) {
                try {
                    foreach ($nic in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
                        if ($nic.Id -ne '{{id:B}}' -or $nic.OperationalStatus -ne 'Up') { continue }
                        foreach ($ip in $nic.GetIPProperties().UnicastAddresses) {
                            if ($ip.Address.AddressFamily -ne 'InterNetwork') { continue }
                            $a = $ip.Address.GetAddressBytes()
                            $mask = $ip.IPv4Mask.GetAddressBytes()
                            if (!(($a[0] -eq 10 -and $mask[0] -eq 255) -or
                                ($a[0] -eq 172 -and ($a[1] -band 240) -eq 16 -and $mask[0] -eq 255 -and $mask[1] -ge 240) -or
                                ($a[0] -eq 192 -and $a[1] -eq 168 -and $mask[0] -eq 255 -and $mask[1] -eq 255)) -or $mask[3] -ge 254) { continue }
                            for ($i=0; $i -lt 4; $i++) { $a[$i] = $a[$i] -bor (255 -bxor $mask[$i]) }
                            $udp = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new($ip.Address,0))
                            try {
                                $udp.EnableBroadcast = $true
                                $dest = [Net.IPEndPoint]::new([Net.IPAddress]::new($a),9)
                                $null = $udp.Send($packet,$packet.Length,$dest)
                                exit 0
                            } finally { $udp.Dispose() }
                        }
                    }
                } catch {}
                Start-Sleep -Seconds 2
            }
            exit 1
            """;
    }

    internal static string Registration(string? script, SecurityIdentifier owner)
    {
        string prefix = $"""
            $ErrorActionPreference = 'Stop'
            $name = 'WindowRelay-Wake-{owner.Value}'
            """;
        if (script == null) return prefix + Environment.NewLine + """
            if (Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq $name) {
                Unregister-ScheduledTask -TaskPath '\' -TaskName $name -Confirm:$false
            }
            """;
        // Script is generated entirely from a typed GUID and numeric packet bytes.
        return prefix + Environment.NewLine + $$"""
            $body = @'
            {{script}}
            '@
            $action = New-ScheduledTaskAction -Execute "$PSHOME\powershell.exe" -Argument ('-NoProfile -NonInteractive -Command "' + $body + '"')
            $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-19' -LogonType ServiceAccount -RunLevel Limited
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 2)
            Register-ScheduledTask -TaskPath '\' -TaskName $name -Action $action -Trigger (New-ScheduledTaskTrigger -AtStartup) -Principal $principal -Settings $settings -Description 'Window Relay sends a Wake-on-LAN request to the other PC at boot.' -Force | Out-Null
            """;
    }

    internal static async Task Update(Dashboard.WakeSettings? next)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var body = next is { Boot: true } ? Script(next.Adapter, next.Target) : null;
        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(shell)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Environment.SystemDirectory,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(Registration(body, identity.User!));
        using var process = Process.Start(start) ?? throw new IOException("Couldn't open Task Scheduler.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("Task Scheduler couldn't change boot wake.");
    }
}
