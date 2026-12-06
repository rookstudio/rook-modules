# Native Windows smoke test for the rook-net sidecar. It starts a local TCP echo
# server, hosts it through rook-net, joins through a second rook-net, and proves
# that bytes traverse the real Windows QUIC sockets and the local proxy.
$ErrorActionPreference = 'Stop'

$binary = (Resolve-Path (Join-Path $PSScriptRoot '..\net\target\release\rook-net.exe')).Path
$token = 'windows-' + [guid]::NewGuid().ToString('N')
$temp = Join-Path ([IO.Path]::GetTempPath()) ('rook-net-windows-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
$hostOut = Join-Path $temp 'host.out'
$hostErr = Join-Path $temp 'host.err'
$joinOut = Join-Path $temp 'join.out'
$joinErr = Join-Path $temp 'join.err'
$hostProcess = $null
$joinProcess = $null
$echoJob = $null

function Read-SidecarEvent {
    param([string]$Path, [string]$Name, $Process)
    $deadline = (Get-Date).AddSeconds(25)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $Path) {
            foreach ($line in Get-Content $Path) {
                try {
                    $event = $line | ConvertFrom-Json
                }
                catch {
                    continue
                }
                if ($event.event -eq $Name) {
                    return $event
                }
            }
        }
        if ($Process.HasExited) {
            throw "rook-net exited before '$Name' with code $($Process.ExitCode)"
        }
        Start-Sleep -Milliseconds 100
    }
    throw "rook-net did not report '$Name' within 25 seconds"
}

try {
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $probe.Start()
    $gamePort = ([Net.IPEndPoint]$probe.LocalEndpoint).Port
    $probe.Stop()

    $echoJob = Start-Job -ScriptBlock {
        param([int]$Port)
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
        $listener.Start()
        try {
            while ($true) {
                $client = $listener.AcceptTcpClient()
                $stream = $client.GetStream()
                $buffer = [byte[]]::new(4096)
                while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    $stream.Write($buffer, 0, $read)
                    $stream.Flush()
                }
                $client.Dispose()
            }
        }
        finally {
            $listener.Stop()
        }
    } -ArgumentList $gamePort

    # Wait for the job to own the port before starting the tunnel.
    $deadline = (Get-Date).AddSeconds(15)
    do {
        Start-Sleep -Milliseconds 100
        $ready = Test-NetConnection -ComputerName 127.0.0.1 -Port $gamePort -InformationLevel Quiet -WarningAction SilentlyContinue
    } while (-not $ready -and (Get-Date) -lt $deadline)
    if (-not $ready) {
        throw 'local echo server did not start'
    }

    $env:ROOK_NET_TOKEN = $token
    $hostProcess = Start-Process -FilePath $binary `
        -ArgumentList @('host', '--port', "$gamePort", '--ttl', '60') `
        -RedirectStandardOutput $hostOut -RedirectStandardError $hostErr `
        -NoNewWindow -PassThru
    $hosting = Read-SidecarEvent -Path $hostOut -Name 'hosting' -Process $hostProcess

    $joinProcess = Start-Process -FilePath $binary `
        -ArgumentList @('join', '--ticket', $hosting.ticket, '--local-port', '0', '--ttl', '60') `
        -RedirectStandardOutput $joinOut -RedirectStandardError $joinErr `
        -NoNewWindow -PassThru
    $joined = Read-SidecarEvent -Path $joinOut -Name 'joined' -Process $joinProcess

    $tcp = [Net.Sockets.TcpClient]::new()
    $tcp.Connect([Net.IPAddress]::Loopback, [int]$joined.localPort)
    $tcp.ReceiveTimeout = 5000
    $stream = $tcp.GetStream()
    $payload = [Text.Encoding]::ASCII.GetBytes('windows-native-netplay')
    $stream.Write($payload, 0, $payload.Length)
    $stream.Flush()
    $reply = [byte[]]::new(64)
    $read = $stream.Read($reply, 0, $reply.Length)
    $text = [Text.Encoding]::ASCII.GetString($reply, 0, $read)
    $tcp.Dispose()
    if ($text -ne 'windows-native-netplay') {
        throw "unexpected tunnel reply '$text'"
    }
    Write-Host "rook-net Windows smoke OK: $text"
}
finally {
    if ($joinProcess -and -not $joinProcess.HasExited) { Stop-Process -Id $joinProcess.Id -Force }
    if ($hostProcess -and -not $hostProcess.HasExited) { Stop-Process -Id $hostProcess.Id -Force }
    if ($echoJob) {
        Stop-Job $echoJob -ErrorAction SilentlyContinue
        Remove-Job $echoJob -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -Recurse -Force $temp -ErrorAction SilentlyContinue
    Remove-Item Env:ROOK_NET_TOKEN -ErrorAction SilentlyContinue
}
