#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [uri] $ContainerUri,
    [Parameter(Mandatory)] [AllowEmptyString()] [string] $Prefix,
    [Parameter(Mandatory)] [ValidateRange(0, [long]::MaxValue)] [long] $LimitBytes,
    [Parameter(Mandatory)] [string] $LedgerPath
)

$ErrorActionPreference = 'Stop'
if (-not $ContainerUri.IsAbsoluteUri -or $ContainerUri.Scheme -cne 'https' -or
    $ContainerUri.Query -or $ContainerUri.Fragment -or $ContainerUri.UserInfo -or
    $ContainerUri.AbsolutePath -cnotmatch '^/[a-z0-9-]+$') {
    throw 'Supply the HTTPS container URI without a trailing slash or credentials.'
}
if ($Prefix -match '(^/|/$|//|\\|(^|/)\.\.?(/|$)|^[a-zA-Z]:|\x00)') {
    throw 'Supply the exact canonical Azure store prefix, or an empty string.'
}
if (-not [IO.Path]::IsPathFullyQualified($LedgerPath)) {
    throw 'Supply an absolute path in an existing private local directory.'
}

function Get-Utf8Digest([string] $Text) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Text)))
}

$LedgerPath = [IO.Path]::GetFullPath($LedgerPath)
$target = 'azureBlob-v1:' + (Get-Utf8Digest ($ContainerUri.AbsoluteUri + [char]0 + $Prefix))
$job = [guid]::NewGuid().ToString('D')
$limit = $LimitBytes.ToString('D19', [Globalization.CultureInfo]::InvariantCulture)
$zero = '0' * 19
$body = @('yabt.azure-comparison-download-v1', $target, $job, $limit, $zero, $zero, '') -join [char]10
$record = [Text.Encoding]::UTF8.GetBytes($body + (Get-Utf8Digest $body) + [char]10)

# Never replace, reset or reopen an existing grant, even when it appears empty.
$options = [IO.FileStreamOptions]::new()
$options.Mode = [IO.FileMode]::CreateNew
$options.Access = [IO.FileAccess]::Write
$options.Share = [IO.FileShare]::None
if (-not $IsWindows) {
    $options.UnixCreateMode = [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite
}
$stream = [IO.FileStream]::new($LedgerPath, $options)
try {
    $stream.Write($record, 0, $record.Length)
    $stream.Flush($true)
} finally {
    $stream.Dispose()
}

[ordered]@{
    ComparisonDownloadLedger = $LedgerPath
    ComparisonDownloadJobId = $job
    ComparisonDownloadLimitBytes = $LimitBytes
} | ConvertTo-Json
