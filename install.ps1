& {
    [CmdletBinding()]
    param()

    $ErrorActionPreference = 'Stop'

    $version = '0.3.0'
    $releaseUrl = 'https://github.com/Alpine-Land-Information-Services/winapp-llm/releases/download/v0.3.0/winapp-llm-v0.3.0-win-x64.zip'
    $expectedHash = 'A7CE6E30A754B84960AA68034E7DC6FCED9AA998EFCEFF41A6B29DF40CCD6F82'
    $installDirectory = Join-Path $env:LOCALAPPDATA 'Programs\winapp-llm'
    $temporaryDirectory = $null
    $originalSecurityProtocol = [Net.ServicePointManager]::SecurityProtocol
    $minimumWinAppVersion = [Version]'0.8.0'

    function Get-WinAppStatus {
        $command = Get-Command 'winapp' -CommandType Application -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if (-not $command) {
            return [PSCustomObject]@{ Found = $false; Compatible = $false; Version = $null; Detail = 'not found' }
        }

        $versionOutput = (& $command.Source --version 2>&1 | Out-String).Trim()
        $versionExitCode = $LASTEXITCODE
        $parsedVersion = $null
        if ($versionExitCode -ne 0 -or -not [Version]::TryParse($versionOutput, [ref]$parsedVersion)) {
            return [PSCustomObject]@{ Found = $true; Compatible = $false; Version = $null; Detail = "unparseable version '$versionOutput'" }
        }

        return [PSCustomObject]@{
            Found = $true
            Compatible = $parsedVersion -ge $minimumWinAppVersion
            Version = $parsedVersion
            Detail = $parsedVersion.ToString()
        }
    }

    try {
        [Net.ServicePointManager]::SecurityProtocol =
            $originalSecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

        $winAppStatus = Get-WinAppStatus
        if (-not $winAppStatus.Compatible) {
            $winget = Get-Command 'winget' -ErrorAction SilentlyContinue
            if (-not $winget) {
                throw "Microsoft winapp $minimumWinAppVersion or newer is required ($($winAppStatus.Detail)), and WinGet is not available to install or upgrade it."
            }

            $wingetOperation = if ($winAppStatus.Found) { 'upgrade' } else { 'install' }
            Write-Host "Running WinGet $wingetOperation for Microsoft winapp..."
            & $winget.Source $wingetOperation --id Microsoft.WinAppCli --exact --silent --disable-interactivity --accept-source-agreements --accept-package-agreements
            if ($LASTEXITCODE -ne 0) {
                throw "WinGet failed to $wingetOperation Microsoft.WinAppCli (exit code $LASTEXITCODE)."
            }

            $winAppStatus = Get-WinAppStatus
            if (-not $winAppStatus.Compatible) {
                throw "WinGet completed, but winapp is still unavailable or incompatible in the current PowerShell session ($($winAppStatus.Detail)). Open a new PowerShell window and run this installer again."
            }
        }

        $temporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) ('winapp-llm-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $temporaryDirectory | Out-Null

        $archivePath = Join-Path $temporaryDirectory 'winapp-llm.zip'
        $extractPath = Join-Path $temporaryDirectory 'extracted'

        Write-Host "Downloading winapp-llm v$version..."
        Invoke-WebRequest -Uri $releaseUrl -OutFile $archivePath -UseBasicParsing

        $actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
        if (-not $actualHash.Equals($expectedHash, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Downloaded archive failed SHA-256 verification. Expected $expectedHash; received $actualHash."
        }

        Expand-Archive -LiteralPath $archivePath -DestinationPath $extractPath
        $sourceExecutable = Join-Path $extractPath 'winapp-llm.exe'
        $sourceLicense = Join-Path $extractPath 'LICENSE'
        if (-not (Test-Path -LiteralPath $sourceExecutable -PathType Leaf) -or
            -not (Test-Path -LiteralPath $sourceLicense -PathType Leaf)) {
            throw 'The verified release archive does not contain winapp-llm.exe and LICENSE.'
        }

        & $sourceExecutable doctor
        if ($LASTEXITCODE -ne 0) {
            throw "The verified winapp-llm release is incompatible with the installed winapp (doctor exit code $LASTEXITCODE). No winapp-llm files or PATH entries were changed."
        }

        New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
        Copy-Item -LiteralPath $sourceExecutable -Destination (Join-Path $installDirectory 'winapp-llm.exe') -Force
        Copy-Item -LiteralPath $sourceLicense -Destination (Join-Path $installDirectory 'LICENSE') -Force

        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        $userEntries = @($userPath -split ';' | Where-Object { -not [String]::IsNullOrWhiteSpace($_) })
        $updatedUserEntries = New-Object System.Collections.Generic.List[string]
        $installEntryAdded = $false
        foreach ($entry in $userEntries) {
            $normalizedEntry = $entry.Trim().TrimEnd('\', '/')
            $normalizedInstallDirectory = $installDirectory.TrimEnd('\', '/')
            if ($normalizedEntry.Equals($normalizedInstallDirectory, [StringComparison]::OrdinalIgnoreCase)) {
                if (-not $installEntryAdded) {
                    $updatedUserEntries.Add($installDirectory)
                    $installEntryAdded = $true
                }
            }
            else {
                $updatedUserEntries.Add($entry)
            }
        }
        if (-not $installEntryAdded) {
            $updatedUserEntries.Add($installDirectory)
        }
        [Environment]::SetEnvironmentVariable('Path', ($updatedUserEntries -join ';'), 'User')

        $processEntries = @($env:Path -split ';' | Where-Object { -not [String]::IsNullOrWhiteSpace($_) })
        $processHasInstallDirectory = $false
        foreach ($entry in $processEntries) {
            if ($entry.Trim().TrimEnd('\', '/').Equals($installDirectory.TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase)) {
                $processHasInstallDirectory = $true
                break
            }
        }
        if (-not $processHasInstallDirectory) {
            $env:Path = (($processEntries + $installDirectory) -join ';')
        }

        $installedExecutable = Join-Path $installDirectory 'winapp-llm.exe'
        & $installedExecutable doctor
        if ($LASTEXITCODE -ne 0) {
            throw "winapp-llm doctor failed (exit code $LASTEXITCODE)."
        }

        Write-Host "winapp-llm v$version installed successfully in $installDirectory"
    }
    finally {
        try {
            if ($temporaryDirectory -and (Test-Path -LiteralPath $temporaryDirectory)) {
                $systemTemp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
                $resolvedTemporaryDirectory = (Resolve-Path -LiteralPath $temporaryDirectory).Path.TrimEnd('\', '/')
                $requiredPrefix = $systemTemp + [IO.Path]::DirectorySeparatorChar
                if (-not $resolvedTemporaryDirectory.StartsWith($requiredPrefix, [StringComparison]::OrdinalIgnoreCase)) {
                    throw "Refusing to clean up a directory outside the system temp directory: $resolvedTemporaryDirectory"
                }

                Remove-Item -LiteralPath $resolvedTemporaryDirectory -Recurse -Force
            }
        }
        finally {
            [Net.ServicePointManager]::SecurityProtocol = $originalSecurityProtocol
        }
    }
}
