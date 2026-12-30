# Local pilot only. Requires PostgreSQL 17 command-line tools and .NET 10.
param([string]$Scratch = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
if ($env:PILOT_OWNER -or $env:PILOT_READER) { throw 'Existing pilot environment detected.' }
$base = (Resolve-Path -LiteralPath $Scratch).Path
$leaf = "mcp273-" + [guid]::NewGuid().ToString('N')
$root = Join-Path $base $leaf
$data = Join-Path $root 'data'
$pw = Join-Path $root 'init.pw'
$oldPassword = $env:PGPASSWORD
$oldEncoding = $env:PGCLIENTENCODING
$started = $false
$created = $false
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
Push-Location $PSScriptRoot
try {
    dotnet build McpPilot.csproj -c Release
    if ($LASTEXITCODE) { throw 'Build failed' }
    New-Item -ItemType Directory -Path $root | Out-Null
    $created = $true
    $env:PGPASSWORD = [guid]::NewGuid().ToString('N')
    $env:PGCLIENTENCODING = 'UTF8'
    $reader = [guid]::NewGuid().ToString('N')
    $env:PGPASSWORD | Set-Content -LiteralPath $pw -Encoding ascii
    initdb -D $data -U pilot_owner -A scram-sha-256 --pwfile=$pw --locale=C -E UTF8 --no-sync | Out-Null
    if ($LASTEXITCODE) { throw 'initdb failed' }
    Remove-Item -LiteralPath $pw
    pg_ctl -D $data -l (Join-Path $root 'postgres.log') -o "-h 127.0.0.1 -p $port -c shared_buffers=24MB -c jit=off" -w start
    if ($LASTEXITCODE) { throw 'pg_ctl failed' }
    $started = $true
    $conn = @('-X','-q','-v','ON_ERROR_STOP=1','-h','127.0.0.1','-p',"$port",'-U','pilot_owner')
    psql @conn -d postgres -c 'create database mcp273'
    if ($LASTEXITCODE) { throw 'Database creation failed' }
    "create role pilot_reader login password '$reader';" | psql @conn -d mcp273
    if ($LASTEXITCODE) { throw 'Reader creation failed' }
    psql @conn -d mcp273 -f fixture.sql
    if ($LASTEXITCODE) { throw 'Fixture failed' }
    $db = "Host=127.0.0.1;Port=$port;Database=mcp273;Timeout=3;Command Timeout=3;Maximum Pool Size=8"
    $env:PILOT_OWNER = "$db;Username=pilot_owner;Password=$env:PGPASSWORD"
    $env:PILOT_READER = "$db;Username=pilot_reader;Password=$reader"
    $env:PGPASSWORD = $null
    dotnet bin/Release/net10.0/McpPilot.dll probe
    if ($LASTEXITCODE) { throw 'Probe failed' }
}
finally {
    Pop-Location
    $env:PGPASSWORD = $oldPassword
    $env:PGCLIENTENCODING = $oldEncoding
    $env:PILOT_OWNER = $null
    $env:PILOT_READER = $null
    if ($started) {
        pg_ctl -D $data -w -m fast stop
        if ($LASTEXITCODE) { throw "Could not stop pilot cluster in $root" }
    }
    if ($created -and (Test-Path -LiteralPath $root)) {
        $folder = Get-Item -LiteralPath $root
        if ($folder.FullName -eq $root -and $folder.Name -eq $leaf -and !$folder.LinkType -and
            !(Test-Path -LiteralPath (Join-Path $data 'postmaster.pid'))) {
            Remove-Item -LiteralPath $folder.FullName -Recurse -Force
        }
    }
}
