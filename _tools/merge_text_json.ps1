param(
    [string]$ChunksDir = "Resources\text",
    [string]$OutputDir = "",
    [string[]]$Languages = @("chs", "cht"),
    [string]$Launch = ""
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = $ChunksDir
}

function Get-FileSha256Hex([string]$Path) {
    return (Get-FileHash -Path $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

$mergedAny = $false

foreach ($lang in $Languages) {
    $langDir = Join-Path $ChunksDir $lang
    if (-not (Test-Path $langDir -PathType Container)) {
        Write-Host "[skip] Chunk directory not found: $langDir"
        continue
    }

    $manifestPath = Join-Path $langDir "manifest.json"
    $chunkFiles = @()

    if (Test-Path $manifestPath -PathType Leaf) {
        $manifest = Get-Content -Path $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($item in $manifest.chunks) {
            $chunkPath = Join-Path $langDir $item.file
            if (-not (Test-Path $chunkPath -PathType Leaf)) {
                throw "Missing chunk listed in manifest: $chunkPath"
            }
            if ($item.sha256) {
                $actual = Get-FileSha256Hex $chunkPath
                if ($actual -ne $item.sha256.ToLowerInvariant()) {
                    throw "SHA-256 mismatch for $chunkPath (expected $($item.sha256), got $actual)"
                }
            }
            $chunkFiles += Get-Item $chunkPath
        }
    } else {
        $chunkFiles = Get-ChildItem -Path $langDir -Filter "*.json" |
            Where-Object { $_.Name -ine "manifest.json" } |
            Sort-Object Name
    }

    if ($chunkFiles.Count -eq 0) {
        throw "No chunk JSON files found in $langDir"
    }

    # Merge into a plain hashtable (TableName -> (Key -> Value))
    $merged = [System.Collections.Generic.Dictionary[string, System.Collections.Generic.Dictionary[string, string]]]::new()
    $entryCount = 0

    foreach ($file in $chunkFiles) {
        $obj = Get-Content -Path $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($tableProp in $obj.PSObject.Properties) {
            $tableName = [string]$tableProp.Name
            if (-not $merged.ContainsKey($tableName)) {
                $merged[$tableName] = [System.Collections.Generic.Dictionary[string, string]]::new()
            }
            $tableDict = $merged[$tableName]
            foreach ($kv in $tableProp.Value.PSObject.Properties) {
                $tableDict[[string]$kv.Name] = [string]$kv.Value
            }
        }
    }

    foreach ($kv in $merged.GetEnumerator()) {
        $entryCount += $kv.Value.Count
    }

    if (-not (Test-Path $OutputDir)) {
        New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    }
    $outFile = Join-Path $OutputDir "$lang.json"

    # Use .NET JavaScriptSerializer / ConvertTo-Json with large depth & no truncation
    $plain = [ordered]@{}
    foreach ($tKey in ($merged.Keys | Sort-Object)) {
        $sub = [ordered]@{}
        foreach ($k in ($merged[$tKey].Keys | Sort-Object)) {
            $sub[$k] = $merged[$tKey][$k]
        }
        $plain[$tKey] = $sub
    }

    $jsonOut = $plain | ConvertTo-Json -Depth 10 -Compress
    [System.IO.File]::WriteAllText($outFile, $jsonOut, [System.Text.UTF8Encoding]::new($false))
    $mergedAny = $true

    $sizeMb = [Math]::Round(((Get-Item $outFile).Length / 1MB), 2)
    Write-Host "[ok] Merged $langDir ($($chunkFiles.Count) chunks) -> $outFile ($sizeMb MB, $($merged.Count) tables, $entryCount entries)"
}

if (-not $mergedAny) {
    throw "No language chunk folders found under $ChunksDir."
}

if (-not [string]::IsNullOrWhiteSpace($Launch)) {
    if (-not (Test-Path $Launch)) {
        throw "Launch target not found: $Launch"
    }
    Write-Host "[launch] Starting $Launch ..."
    Start-Process -FilePath $Launch -WorkingDirectory (Split-Path -Parent $Launch)
}
