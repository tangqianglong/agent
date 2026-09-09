[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$RepositoryRoot = ".",
    [string]$ToolCacheDirectory = $env:CODING_AGENT_KUBERNETES_TOOL_CACHE,
    [string]$ArtifactAttemptId = $env:CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID,
    # Select a venv/toolchain without prepending or otherwise mutating PATH.
    [string]$PythonExecutable = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$KUBERNETES_VERSION = "1.36.0"
$KUBERNETES_SCHEMA_COMMIT = "c8f4e61c63bc529749125ac566bccc6986e08d45"
$KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256 = "550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2"
$KUSTOMIZE_VERSION = "5.8.1"
$KUSTOMIZE_WINDOWS_AMD64_SHA256 = "8ec7f5e815e526d4622c06df0a7793d8cfb6eb1c74f816b46166097fef8b26c6"
$KUBECONFORM_VERSION = "0.8.0"
$KUBECONFORM_TIMEOUT_SECONDS = "180"
$KUBECONFORM_WINDOWS_AMD64_SHA256 = "e3f56102bcf4f50b034a567e2482a1c5330799983ddd655952310211aef73d93"
$KUBE_LINTER_VERSION = "0.8.3"
$KUBE_LINTER_WINDOWS_AMD64_SHA256 = "8b0ccf51f18ab786fdcdede55046afc701a75c75122e046a2f0d3244bc91274a"

function Fail([string]$Message) {
    throw "Kubernetes production manifest gate failed: $Message"
}

function Resolve-PythonExecutable {
    param([string]$RequestedPath)

    if ([string]::IsNullOrEmpty($RequestedPath)) {
        return (Get-Command python.exe -ErrorAction Stop).Source
    }
    if (-not [System.IO.Path]::IsPathFullyQualified($RequestedPath)) {
        Fail "explicit Python executable must be a fully qualified path"
    }

    # Resolve the supplied file itself, never fall back to a PATH candidate.
    # Validate the final symlink target, not just an apparent .exe suffix.
    try {
        $target = Get-Item -LiteralPath $RequestedPath -ErrorAction Stop
        if ($target -is [System.IO.FileInfo]) {
            $linkTarget = $target.ResolveLinkTarget($true)
            if ($null -ne $linkTarget) {
                $target = $linkTarget
            }
        }
    }
    catch {
        Fail "explicit Python executable must identify an accessible native .exe file"
    }
    if ($target -isnot [System.IO.FileInfo] -or -not $target.Exists -or
        -not $target.Extension.Equals(".exe", [System.StringComparison]::OrdinalIgnoreCase)) {
        Fail "explicit Python executable must identify an accessible native .exe file"
    }
    return $target.FullName
}

function Invoke-CheckedNative {
    param(
        [Parameter(Mandatory = $true)]
        [string]$FilePath,
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,
        [Parameter(Mandatory = $true)]
        [string]$Description
    )

    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        Fail "$Description exited with code $LASTEXITCODE."
    }
}

function Invoke-CapturedNative {
    param(
        [Parameter(Mandatory = $true)]
        [string]$FilePath,
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,
        [Parameter(Mandatory = $true)]
        [string]$Description
    )

    $output = @(& $FilePath @Arguments)
    if ($LASTEXITCODE -ne 0) {
        Fail "$Description exited with code $LASTEXITCODE."
    }

    if ($output.Count -eq 0) {
        return ""
    }

    return (($output | ForEach-Object { [string]$_ }) -join "`n") + "`n"
}

function Write-LfUtf8 {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Content
    )

    $normalized = $Content.Replace("`r`n", "`n").Replace("`r", "`n")
    [System.IO.File]::WriteAllText(
        $Path,
        $normalized,
        [System.Text.UTF8Encoding]::new($false))
}

function Test-VerifiedFile {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [Parameter(Mandatory = $true)]
        [string]$ExpectedSha256
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $false
    }

    try {
        return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $ExpectedSha256
    }
    catch {
        return $false
    }
}

function Publish-VerifiedCacheFile {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Source,
        [Parameter(Mandatory = $true)]
        [string]$CachePath,
        [Parameter(Mandatory = $true)]
        [string]$ExpectedSha256
    )

    $cacheDirectory = Split-Path -Parent $CachePath
    if ([string]::IsNullOrWhiteSpace($cacheDirectory) -or
        -not (Test-Path -LiteralPath $cacheDirectory -PathType Container)) {
        Fail "Kubernetes tool cache directory does not exist: $cacheDirectory"
    }

    # Keep the staging leaf short: repeating the digest-qualified cache leaf can exceed MAX_PATH
    # for operator-supplied deep cache roots even when the final cache entry itself is valid.
    $cacheTemporaryPath = Join-Path $cacheDirectory ("." + [guid]::NewGuid().ToString("N") + ".tmp")
    try {
        Copy-Item -LiteralPath $Source -Destination $cacheTemporaryPath -Force
        if (-not (Test-VerifiedFile -Path $cacheTemporaryPath -ExpectedSha256 $ExpectedSha256)) {
            Fail "refusing to publish an invalid Kubernetes tool cache entry"
        }

        Move-Item -LiteralPath $cacheTemporaryPath -Destination $CachePath -Force
        if (-not (Test-VerifiedFile -Path $CachePath -ExpectedSha256 $ExpectedSha256)) {
            Fail "published Kubernetes tool cache entry failed SHA-256 verification"
        }
    }
    finally {
        Remove-Item -LiteralPath $cacheTemporaryPath -Force -ErrorAction SilentlyContinue
    }
}

function Download-VerifiedFile {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Url,
        [Parameter(Mandatory = $true)]
        [string]$ExpectedSha256,
        [Parameter(Mandatory = $true)]
        [string]$Destination,
        [Parameter(Mandatory = $true)]
        [string]$CurlPath,
        [Parameter(Mandatory = $true)]
        [string]$CacheDirectory,
        [Parameter(Mandatory = $true)]
        [string]$CacheFileName
    )

    $cachePath = Join-Path $CacheDirectory ($ExpectedSha256 + "-" + $CacheFileName)
    if (Test-VerifiedFile -Path $cachePath -ExpectedSha256 $ExpectedSha256) {
        Copy-Item -LiteralPath $cachePath -Destination $Destination -Force
        if (-not (Test-VerifiedFile -Path $Destination -ExpectedSha256 $ExpectedSha256)) {
            Fail "copied Kubernetes tool cache entry failed SHA-256 verification: $CacheFileName"
        }

        Write-Host "Using verified Kubernetes tool cache entry: $CacheFileName"
        return
    }

    $downloadTemporaryPath = $Destination + ".download"
    try {
        Invoke-CheckedNative -FilePath $CurlPath -Arguments @(
            "--fail",
            "--location",
            "--proto", "=https",
            "--tlsv1.2",
            "--retry", "3",
            "--retry-all-errors",
            "--connect-timeout", "15",
            "--max-time", "180",
            "--output", $downloadTemporaryPath,
            $Url
        ) -Description "download $Url"

        if (-not (Test-VerifiedFile -Path $downloadTemporaryPath -ExpectedSha256 $ExpectedSha256)) {
            Fail "download SHA-256 verification failed: $Url"
        }

        Move-Item -LiteralPath $downloadTemporaryPath -Destination $Destination -Force
        Publish-VerifiedCacheFile -Source $Destination -CachePath $cachePath -ExpectedSha256 $ExpectedSha256
    }
    finally {
        Remove-Item -LiteralPath $downloadTemporaryPath -Force -ErrorAction SilentlyContinue
    }
}

$repositoryRootPath = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$tempBasePath = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
if ([string]::IsNullOrWhiteSpace($ToolCacheDirectory)) {
    $cacheBasePath = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if ([string]::IsNullOrWhiteSpace($cacheBasePath)) {
        $cacheBasePath = $tempBasePath
    }

    $ToolCacheDirectory = Join-Path $cacheBasePath "CodingAgent/Cache/kubernetes-manifest-tools"
}

$toolCachePath = [System.IO.Path]::GetFullPath($ToolCacheDirectory)
if (Test-Path -LiteralPath $toolCachePath -PathType Leaf) {
    Fail "Kubernetes tool cache path is a file: $toolCachePath"
}

$downloadCachePath = Join-Path $toolCachePath "downloads/windows-amd64"
New-Item -ItemType Directory -Path $downloadCachePath -Force | Out-Null
$tempBasePrefix = $tempBasePath.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
$workDirectory = Join-Path $tempBasePath ("coding-agent-kubernetes-gate-" + [guid]::NewGuid().ToString("N"))
$workDirectory = [System.IO.Path]::GetFullPath($workDirectory)
$workLeafName = [System.IO.Path]::GetFileName($workDirectory)
if (-not $workDirectory.StartsWith($tempBasePrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not $workLeafName.StartsWith("coding-agent-kubernetes-gate-", [System.StringComparison]::Ordinal)) {
    Fail "refusing unsafe temporary directory: $workDirectory"
}

New-Item -ItemType Directory -Path $workDirectory | Out-Null

$artifactContractPrepared = $false
$artifactContractPassed = $false
$artifactAttemptIdValue = ""

try {
    $toolsDirectory = Join-Path $workDirectory "tools"
    New-Item -ItemType Directory -Path $toolsDirectory | Out-Null

    $curl = (Get-Command curl.exe -ErrorAction Stop).Source
    $python = Resolve-PythonExecutable -RequestedPath $PythonExecutable

    $artifactPrepareArguments = @(
        (Join-Path $repositoryRootPath "tools/ci/kubernetes_artifact_contract.py"),
        "prepare",
        "--repository-root", $repositoryRootPath
    )
    if (-not [string]::IsNullOrWhiteSpace($ArtifactAttemptId)) {
        $artifactPrepareArguments += @("--attempt-id", $ArtifactAttemptId)
    }
    $artifactAttemptIdValue = (Invoke-CapturedNative `
        -FilePath $python `
        -Arguments $artifactPrepareArguments `
        -Description "Kubernetes artifact contract preparation").Trim()
    if ([string]::IsNullOrWhiteSpace($artifactAttemptIdValue)) {
        Fail "artifact contract did not return an attempt ID"
    }
    $artifactContractPrepared = $true

    $kustomizeArchive = Join-Path $workDirectory "kustomize.zip"
    $kubeconformArchive = Join-Path $workDirectory "kubeconform.zip"
    $kubeLinterDownload = Join-Path $workDirectory "kube-linter.exe"

    Download-VerifiedFile `
        -Url "https://github.com/kubernetes-sigs/kustomize/releases/download/kustomize/v$KUSTOMIZE_VERSION/kustomize_v${KUSTOMIZE_VERSION}_windows_amd64.zip" `
        -ExpectedSha256 $KUSTOMIZE_WINDOWS_AMD64_SHA256 `
        -Destination $kustomizeArchive `
        -CurlPath $curl `
        -CacheDirectory $downloadCachePath `
        -CacheFileName "kustomize-v${KUSTOMIZE_VERSION}-windows-amd64.zip"
    Download-VerifiedFile `
        -Url "https://github.com/yannh/kubeconform/releases/download/v$KUBECONFORM_VERSION/kubeconform-windows-amd64.zip" `
        -ExpectedSha256 $KUBECONFORM_WINDOWS_AMD64_SHA256 `
        -Destination $kubeconformArchive `
        -CurlPath $curl `
        -CacheDirectory $downloadCachePath `
        -CacheFileName "kubeconform-v${KUBECONFORM_VERSION}-windows-amd64.zip"
    Download-VerifiedFile `
        -Url "https://github.com/stackrox/kube-linter/releases/download/v$KUBE_LINTER_VERSION/kube-linter.exe" `
        -ExpectedSha256 $KUBE_LINTER_WINDOWS_AMD64_SHA256 `
        -Destination $kubeLinterDownload `
        -CurlPath $curl `
        -CacheDirectory $downloadCachePath `
        -CacheFileName "kube-linter-v${KUBE_LINTER_VERSION}-windows-amd64.exe"

    Expand-Archive -LiteralPath $kustomizeArchive -DestinationPath $toolsDirectory -Force
    Expand-Archive -LiteralPath $kubeconformArchive -DestinationPath $toolsDirectory -Force
    Copy-Item -LiteralPath $kubeLinterDownload -Destination (Join-Path $toolsDirectory "kube-linter.exe") -Force

    $kustomizeBinary = Join-Path $toolsDirectory "kustomize.exe"
    $kubeconformBinary = Join-Path $toolsDirectory "kubeconform.exe"
    $kubeLinterBinary = Join-Path $toolsDirectory "kube-linter.exe"
    foreach ($binary in @($kustomizeBinary, $kubeconformBinary, $kubeLinterBinary)) {
        if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) {
            Fail "verified tool binary is missing: $binary"
        }
    }

    $kustomizeObservedVersion = (Invoke-CapturedNative -FilePath $kustomizeBinary -Arguments @("version") -Description "kustomize version").Trim()
    $kubeconformObservedVersion = (Invoke-CapturedNative -FilePath $kubeconformBinary -Arguments @("-v") -Description "kubeconform version").Trim()
    $kubeLinterObservedVersion = (Invoke-CapturedNative -FilePath $kubeLinterBinary -Arguments @("version") -Description "kube-linter version").Trim()
    if ($kustomizeObservedVersion -cne "v$KUSTOMIZE_VERSION") { Fail "unexpected kustomize version: $kustomizeObservedVersion" }
    if ($kubeconformObservedVersion -cne "v$KUBECONFORM_VERSION") { Fail "unexpected kubeconform version: $kubeconformObservedVersion" }
    if ($kubeLinterObservedVersion -cne $KUBE_LINTER_VERSION) { Fail "unexpected kube-linter version: $kubeLinterObservedVersion" }

    Invoke-CheckedNative -FilePath $python -Arguments @(
        (Join-Path $repositoryRootPath "tools/ci/validate_kubernetes_production_contract.py"),
        $repositoryRootPath
    ) -Description "Kubernetes repository contract validator"

    # The contract CLI validates this same environment value before any artifact write.
    $artifactRootPath = $env:CODING_AGENT_KUBERNETES_ARTIFACT_ROOT
    if ($null -eq $artifactRootPath) {
        $artifactRootPath = Join-Path $repositoryRootPath "artifacts"
    }
    $artifactsDirectory = Join-Path $artifactRootPath "kubernetes"
    $renderedBasePath = Join-Path $artifactsDirectory "rendered-base.yaml"
    $renderedAzureKeyVaultOverlayPath = Join-Path $artifactsDirectory "rendered-azure-key-vault-overlay.yaml"
    $validationInputPath = Join-Path $artifactsDirectory "validation-input.yaml"
    $schemaBundleEvidencePath = Join-Path $artifactsDirectory "kubernetes-schema-bundle.json"

    Invoke-CheckedNative -FilePath $python -Arguments @(
        (Join-Path $repositoryRootPath "tools/ci/verify_kubernetes_schema_bundle.py"),
        "--repository-root", $repositoryRootPath,
        "--evidence-output", $schemaBundleEvidencePath
    ) -Description "vendored Kubernetes schema bundle verification"

    $renderedBase = Invoke-CapturedNative -FilePath $kustomizeBinary -Arguments @(
        "build",
        "--load-restrictor", "LoadRestrictionsRootOnly",
        (Join-Path $repositoryRootPath "deploy/kubernetes")
    ) -Description "kustomize render"
    if ([string]::IsNullOrWhiteSpace($renderedBase)) {
        Fail "kustomize produced an empty deployment manifest"
    }
    Write-LfUtf8 -Path $renderedBasePath -Content $renderedBase

    $renderedAzureKeyVaultOverlay = Invoke-CapturedNative -FilePath $kustomizeBinary -Arguments @(
        "build",
        "--load-restrictor", "LoadRestrictionsRootOnly",
        (Join-Path $repositoryRootPath "deploy/kubernetes-overlays/azure-key-vault")
    ) -Description "Azure Key Vault overlay kustomize render"
    if ([string]::IsNullOrWhiteSpace($renderedAzureKeyVaultOverlay)) {
        Fail "kustomize produced an empty Azure Key Vault overlay manifest"
    }
    Write-LfUtf8 -Path $renderedAzureKeyVaultOverlayPath -Content $renderedAzureKeyVaultOverlay

    Invoke-CheckedNative -FilePath $python -Arguments @(
        (Join-Path $repositoryRootPath "tools/ci/validate_azure_key_vault_overlay.py"),
        $repositoryRootPath,
        "--rendered", $renderedAzureKeyVaultOverlayPath
    ) -Description "Azure Key Vault overlay source and rendered contract validator"

    $migrationYaml = [System.IO.File]::ReadAllText(
        (Join-Path $repositoryRootPath "deploy/kubernetes/sql-migration-job.yaml"),
        [System.Text.Encoding]::UTF8).Replace("`r`n", "`n").Replace("`r", "`n")
    $cleanupRollbackPreflightYaml = [System.IO.File]::ReadAllText(
        (Join-Path $repositoryRootPath "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml"),
        [System.Text.Encoding]::UTF8).Replace("`r`n", "`n").Replace("`r", "`n")
    $validationInput = $renderedBase.TrimEnd("`n") + "`n---`n" +
        $migrationYaml.Trim("`n") + "`n---`n" +
        $cleanupRollbackPreflightYaml.TrimStart("`n")
    if (-not $validationInput.EndsWith("`n", [System.StringComparison]::Ordinal)) {
        $validationInput += "`n"
    }
    Write-LfUtf8 -Path $validationInputPath -Content $validationInput

    $schemaRoot = (Join-Path $repositoryRootPath "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict").Replace("\", "/")
    $schemaLocation = "$schemaRoot/{{.ResourceKind}}{{.KindSuffix}}.json"
    $kubeconformJson = Invoke-CapturedNative -FilePath $python -Arguments @(
        (Join-Path $repositoryRootPath "tools/ci/run_bounded_process.py"),
        "--timeout-seconds", $KUBECONFORM_TIMEOUT_SECONDS,
        "--",
        $kubeconformBinary,
        "-exit-on-error",
        "-strict",
        "-summary",
        "-output", "json",
        "-kubernetes-version", $KUBERNETES_VERSION,
        "-schema-location", $schemaLocation,
        $validationInputPath,
        $renderedAzureKeyVaultOverlayPath
    ) -Description "bounded kubeconform strict schema validation"
    Write-LfUtf8 -Path (Join-Path $artifactsDirectory "kubeconform.json") -Content $kubeconformJson

    $kubeLinterChecks = @(
        "default-service-account",
        "deprecated-service-account-field",
        "docker-sock",
        "drop-net-raw-capability",
        "duplicate-env-var",
        "env-var-secret",
        "exposed-services",
        "host-ipc",
        "host-network",
        "host-pid",
        "invalid-target-ports",
        "job-ttl-seconds-after-finished",
        "latest-tag",
        "liveness-port",
        "mismatching-selector",
        "no-anti-affinity",
        "no-extensions-v1beta",
        "no-read-only-root-fs",
        "non-existent-service-account",
        "non-isolated-pod",
        "pdb-max-unavailable",
        "pdb-min-available",
        "pdb-unhealthy-pod-eviction-policy",
        "privilege-escalation-container",
        "privileged-container",
        "readiness-port",
        "run-as-non-root",
        "sensitive-host-mounts",
        "ssh-port",
        "startup-port",
        "unsafe-proc-mount",
        "unsafe-sysctls",
        "unset-cpu-requirements",
        "unset-memory-requirements",
        "use-namespace",
        "writable-host-mount"
    )
    $kubeLinterArguments = @(
        "lint",
        "--do-not-auto-add-defaults",
        "--fail-if-no-objects-found",
        "--format", "json",
        "--output", (Join-Path $artifactsDirectory "kube-linter.json")
    )
    foreach ($check in $kubeLinterChecks) {
        $kubeLinterArguments += @("--include", $check)
    }
    $kubeLinterArguments += @($validationInputPath, $renderedAzureKeyVaultOverlayPath)
    Invoke-CheckedNative -FilePath $kubeLinterBinary -Arguments $kubeLinterArguments -Description "kube-linter security validation"

    $renderedSha256 = (Get-FileHash -LiteralPath $renderedBasePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $renderedAzureKeyVaultOverlaySha256 = (Get-FileHash -LiteralPath $renderedAzureKeyVaultOverlayPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $validationSha256 = (Get-FileHash -LiteralPath $validationInputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $toolchainEvidence = @(
        "platform=windows-amd64",
        "kubernetes=$KUBERNETES_VERSION",
        "kubernetes-schema-commit=$KUBERNETES_SCHEMA_COMMIT",
        "kubernetes-schema-bundle-manifest-sha256=$KUBERNETES_SCHEMA_BUNDLE_MANIFEST_SHA256",
        "kustomize=$KUSTOMIZE_VERSION sha256=$KUSTOMIZE_WINDOWS_AMD64_SHA256",
        "kubeconform=$KUBECONFORM_VERSION sha256=$KUBECONFORM_WINDOWS_AMD64_SHA256",
        "kube-linter=$KUBE_LINTER_VERSION sha256=$KUBE_LINTER_WINDOWS_AMD64_SHA256",
        "$renderedSha256  artifacts/kubernetes/rendered-base.yaml",
        "$renderedAzureKeyVaultOverlaySha256  artifacts/kubernetes/rendered-azure-key-vault-overlay.yaml",
        "$validationSha256  artifacts/kubernetes/validation-input.yaml"
    ) -join "`n"
    Write-LfUtf8 -Path (Join-Path $artifactsDirectory "toolchain-and-input-sha256.txt") -Content ($toolchainEvidence + "`n")

    Invoke-CheckedNative -FilePath $python -Arguments @(
        (Join-Path $repositoryRootPath "tools/ci/kubernetes_artifact_contract.py"),
        "complete",
        "--repository-root", $repositoryRootPath,
        "--attempt-id", $artifactAttemptIdValue
    ) -Description "Kubernetes artifact contract completion"
    $artifactContractPassed = $true

    Write-Host "Kubernetes v$KUBERNETES_VERSION Windows base and Azure Key Vault overlay render, strict schema and security lint gate passed."
}
catch {
    $originalError = $_
    if ($artifactContractPrepared -and -not $artifactContractPassed) {
        try {
            Invoke-CheckedNative -FilePath $python -Arguments @(
                (Join-Path $repositoryRootPath "tools/ci/kubernetes_artifact_contract.py"),
                "fail",
                "--repository-root", $repositoryRootPath,
                "--attempt-id", $artifactAttemptIdValue,
                "--exit-code", "1",
                "--reason", "gate-failed"
            ) -Description "Kubernetes artifact failure finalization"
        }
        catch {
            Write-Warning "Kubernetes artifact failure finalization failed; evidence must not be uploaded: $($_.Exception.Message)"
        }
    }
    throw $originalError
}
finally {
    $resolvedCleanupPath = [System.IO.Path]::GetFullPath($workDirectory)
    $cleanupLeafName = [System.IO.Path]::GetFileName($resolvedCleanupPath)
    if ($resolvedCleanupPath.StartsWith($tempBasePrefix, [System.StringComparison]::OrdinalIgnoreCase) -and
        $cleanupLeafName.StartsWith("coding-agent-kubernetes-gate-", [System.StringComparison]::Ordinal)) {
        Remove-Item -LiteralPath $resolvedCleanupPath -Recurse -Force -ErrorAction SilentlyContinue
    }
    else {
        Write-Warning "Refusing unsafe temporary cleanup path: $resolvedCleanupPath"
    }
}
