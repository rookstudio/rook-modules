# Native Windows smoke test for the rook-net sidecar. It starts local TCP and UDP
# echo servers, hosts them through rook-net, joins through a second rook-net, and
# proves that bytes and datagrams traverse the real Windows QUIC sockets.
$ErrorActionPreference = 'Stop'

$binary = (Resolve-Path (Join-Path $PSScriptRoot '..\net\target\release\rook-net.exe')).Path
$token = 'windows-' + [guid]::NewGuid().ToString('N')
$controlToken = 'control-' + [guid]::NewGuid().ToString('N')
$temp = Join-Path ([IO.Path]::GetTempPath()) ('rook-net-windows-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
$hostOut = Join-Path $temp 'host.out'
$hostErr = Join-Path $temp 'host.err'
$joinOut = Join-Path $temp 'join.out'
$joinErr = Join-Path $temp 'join.err'
$hostProcess = $null
$joinProcess = $null
$echoJob = $null
$udpEchoJob = $null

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

function Send-Control {
    param([int]$Port, [hashtable]$Command)
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $client.Connect([Net.IPAddress]::Loopback, $Port)
        $stream = $client.GetStream()
        $utf8 = [Text.UTF8Encoding]::new($false)
        $writer = [IO.StreamWriter]::new($stream, $utf8, 1024, $true)
        $reader = [IO.StreamReader]::new($stream, $utf8, $false, 1024, $true)
        $writer.NewLine = "`n"
        $writer.WriteLine("ROOKCTL1 $controlToken")
        $writer.WriteLine(($Command | ConvertTo-Json -Compress))
        $writer.Flush()
        $line = $reader.ReadLine()
        if (-not $line) {
            throw 'control socket closed without an answer'
        }
        return $line | ConvertFrom-Json
    }
    finally {
        $client.Dispose()
    }
}

try {
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $probe.Start()
    $gamePort = ([Net.IPEndPoint]$probe.LocalEndpoint).Port
    $probe.Stop()

    $udpProbe = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $udpGamePort = ([Net.IPEndPoint]$udpProbe.Client.LocalEndPoint).Port
    $udpProbe.Dispose()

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

    $udpEchoJob = Start-Job -ScriptBlock {
        param([int]$Port)
        $server = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, $Port))
        $server.Client.ReceiveTimeout = 1000
        try {
            while ($true) {
                $remote = [Net.IPEndPoint]::new([Net.IPAddress]::Any, 0)
                try {
                    $payload = $server.Receive([ref]$remote)
                }
                catch [System.Net.Sockets.SocketException] {
                    continue
                }
                $reply = [Text.Encoding]::ASCII.GetBytes('udp:' + [Text.Encoding]::ASCII.GetString($payload))
                $server.Send($reply, $reply.Length, $remote) | Out-Null
            }
        }
        finally {
            $server.Dispose()
        }
    } -ArgumentList $udpGamePort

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
    $env:ROOK_NET_CONTROL_TOKEN = $controlToken
    $hostProcess = Start-Process -FilePath $binary `
        -ArgumentList @('host', '--port', "$gamePort", '--udp-port', "$udpGamePort", '--ttl', '120', '--admission') `
        -RedirectStandardOutput $hostOut -RedirectStandardError $hostErr `
        -NoNewWindow -PassThru
    $hosting = Read-SidecarEvent -Path $hostOut -Name 'hosting' -Process $hostProcess
    if ($hosting.admission -ne 'prompt' -or -not $hosting.controlPort) {
        throw 'host did not advertise prompt admission and a control port'
    }

    $joinProcess = Start-Process -FilePath $binary `
        -ArgumentList @('join', '--ticket', $hosting.ticket, '--local-port', '0', '--udp-local-port', '0', '--ttl', '120', '--stats-interval', '1') `
        -RedirectStandardOutput $joinOut -RedirectStandardError $joinErr `
        -NoNewWindow -PassThru
    $request = Read-SidecarEvent -Path $hostOut -Name 'admission-request' -Process $hostProcess
    $pending = Send-Control -Port ([int]$hosting.controlPort) -Command @{ command = 'list' }
    if (-not $pending.ok -or $pending.admission -ne 'prompt') {
        throw 'control list did not report prompt admission'
    }
    $pendingPeer = @($pending.peers | Where-Object { $_.id -eq $request.id -and $_.state -eq 'pending' })
    if ($pendingPeer.Count -ne 1) {
        throw 'pending endpoint is missing from the control list'
    }
    $approve = Send-Control -Port ([int]$hosting.controlPort) -Command @{ command = 'approve'; guest = $request.id }
    if (-not $approve.ok) {
        throw "approve failed: $($approve.error)"
    }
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
    if (-not $joined.udpLocalPort) {
        throw 'join did not report a local UDP proxy port'
    }

    $udp = [Net.Sockets.UdpClient]::new()
    try {
        $udp.Client.ReceiveTimeout = 5000
        $udp.Connect([Net.IPAddress]::Loopback, [int]$joined.udpLocalPort)
        $udpPayload = [Text.Encoding]::ASCII.GetBytes('windows-native-udp')
        $udp.Send($udpPayload, $udpPayload.Length) | Out-Null
        $udpRemote = [Net.IPEndPoint]::new([Net.IPAddress]::Any, 0)
        $udpReply = $udp.Receive([ref]$udpRemote)
        $udpText = [Text.Encoding]::ASCII.GetString($udpReply)
    }
    finally {
        $udp.Dispose()
    }
    if ($udpText -ne 'udp:windows-native-udp') {
        throw "unexpected UDP tunnel reply '$udpText'"
    }

    $drop = Send-Control -Port ([int]$hosting.controlPort) -Command @{ command = 'drop'; guest = $request.id }
    if (-not $drop.ok) {
        throw "drop failed: $($drop.error)"
    }
    $null = Read-SidecarEvent -Path $joinOut -Name 'reconnected' -Process $joinProcess
    $deadline = (Get-Date).AddSeconds(15)
    $second = ''
    while ((Get-Date) -lt $deadline -and $second -ne 'windows-native-reconnect') {
        $tcp2 = [Net.Sockets.TcpClient]::new()
        try {
            $tcp2.Connect([Net.IPAddress]::Loopback, [int]$joined.localPort)
            $tcp2.ReceiveTimeout = 5000
            $stream2 = $tcp2.GetStream()
            $payload2 = [Text.Encoding]::ASCII.GetBytes('windows-native-reconnect')
            $stream2.Write($payload2, 0, $payload2.Length)
            $stream2.Flush()
            $reply2 = [byte[]]::new(64)
            $read2 = $stream2.Read($reply2, 0, $reply2.Length)
            $second = [Text.Encoding]::ASCII.GetString($reply2, 0, $read2)
        }
        catch {
            Start-Sleep -Milliseconds 200
        }
        finally {
            $tcp2.Dispose()
        }
    }
    if ($second -ne 'windows-native-reconnect') {
        throw "unexpected tunnel reply after reconnect '$second'"
    }

    $kick = Send-Control -Port ([int]$hosting.controlPort) -Command @{ command = 'kick'; guest = $request.id }
    if (-not $kick.ok) {
        throw "kick failed: $($kick.error)"
    }
    $deadline = (Get-Date).AddSeconds(20)
    while (-not $joinProcess.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
    }
    if (-not $joinProcess.HasExited) {
        throw 'guest did not stop after a kick'
    }
    if (-not (Select-String -Path $joinOut -Pattern '"event":"reconnect-denied"' -SimpleMatch -Quiet)) {
        throw 'guest did not report reconnect-denied after a kick'
    }
    $denied = Send-Control -Port ([int]$hosting.controlPort) -Command @{ command = 'list' }
    $deniedPeer = @($denied.peers | Where-Object {
        $_.id -eq $request.id -and $_.state -eq 'denied' -and -not $_.connected
    })
    if ($deniedPeer.Count -ne 1) {
        throw 'kicked endpoint is not listed as denied and disconnected'
    }

    Write-Host "rook-net Windows smoke OK: $text / $udpText / admission / drop-reconnect / kick"
}
finally {
    if ($joinProcess -and -not $joinProcess.HasExited) { Stop-Process -Id $joinProcess.Id -Force }
    if ($hostProcess -and -not $hostProcess.HasExited) { Stop-Process -Id $hostProcess.Id -Force }
    if ($echoJob) {
        Stop-Job $echoJob -ErrorAction SilentlyContinue
        Remove-Job $echoJob -Force -ErrorAction SilentlyContinue
    }
    if ($udpEchoJob) {
        Stop-Job $udpEchoJob -ErrorAction SilentlyContinue
        Remove-Job $udpEchoJob -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -Recurse -Force $temp -ErrorAction SilentlyContinue
    Remove-Item Env:ROOK_NET_TOKEN -ErrorAction SilentlyContinue
    Remove-Item Env:ROOK_NET_CONTROL_TOKEN -ErrorAction SilentlyContinue
}
