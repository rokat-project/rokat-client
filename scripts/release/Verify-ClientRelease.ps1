#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][string]$PublicKey,
    [Parameter(Mandatory)][string]$KeyId,
    [Parameter(Mandatory)][string]$Version
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-BoundedReleaseFile([string]$Path, [int]$Limit) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -le 0 -or $stream.Length -gt $Limit) { throw 'Недопустимый размер файла.' }
        $bytes = [byte[]]::new([int]$stream.Length)
        $stream.ReadExactly($bytes)
        if ($stream.ReadByte() -ne -1) { throw 'Размер файла изменился при чтении.' }
        return ,$bytes
    } finally { $stream.Dispose() }
}

function Read-ReleaseJson([byte[]]$Bytes) {
    try {
        $encoding = [Text.UTF8Encoding]::new($false, $true)
        $options = [Text.Json.JsonDocumentOptions]::new()
        $options.MaxDepth = 16
        return [Text.Json.JsonDocument]::Parse($encoding.GetString($Bytes), $options)
    } catch { throw 'Некорректный JSON или UTF-8.' }
}

function Assert-ReleaseObject([Text.Json.JsonElement]$Element, [string[]]$Allowed, [string[]]$Required) {
    if ($Element.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Ожидался объект JSON.' }
    $allowedNames = [Collections.Generic.HashSet[string]]::new($Allowed, [StringComparer]::Ordinal)
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($property in $Element.EnumerateObject()) {
        if (-not $allowedNames.Contains($property.Name) -or -not $seen.Add($property.Name)) {
            throw 'Неизвестное или повторяющееся поле JSON.'
        }
    }
    foreach ($name in $Required) {
        if (-not $seen.Contains($name)) { throw "Отсутствует поле $name." }
    }
}

function Get-ReleaseString([Text.Json.JsonElement]$Element, [string]$Name) {
    $value = $Element.GetProperty($Name)
    if ($value.ValueKind -ne [Text.Json.JsonValueKind]::String) { throw "Некорректное поле $Name." }
    return $value.GetString()
}

function Get-ReleaseInteger([Text.Json.JsonElement]$Element, [string]$Name) {
    $value = $Element.GetProperty($Name)
    [long]$number = 0
    if ($value.ValueKind -ne [Text.Json.JsonValueKind]::Number -or -not $value.TryGetInt64([ref]$number)) {
        throw "Некорректное поле $Name."
    }
    return $number
}

function Assert-ReleaseText([string]$Actual, [string]$Expected, [string]$Name) {
    if (-not [string]::Equals($Actual, $Expected, [StringComparison]::Ordinal)) { throw "Некорректное поле $Name." }
}

function ConvertFrom-ReleaseBase64([string]$Value) {
    try { $bytes = [Convert]::FromBase64String($Value) }
    catch { throw 'Некорректный Base64.' }
    if ($bytes.Length -eq 0 -or -not [string]::Equals([Convert]::ToBase64String($bytes), $Value, [StringComparison]::Ordinal)) {
        throw 'Неканонический Base64.'
    }
    return ,$bytes
}

$envelope = $null
$payload = $null
$rsa = $null
$archiveStream = $null
try {
    if (-not [regex]::IsMatch($KeyId, '\A[0-9a-f]{64}\z')) { throw 'Некорректный доверенный отпечаток ключа.' }
    if (-not [regex]::IsMatch($Version, '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z')) {
        throw 'Некорректная ожидаемая версия.'
    }
    [version]$parsedVersion = $null
    if (-not [version]::TryParse($Version, [ref]$parsedVersion) -or $parsedVersion.Build -lt 0 -or
        $parsedVersion.Revision -ge 0 -or $parsedVersion.ToString() -cne $Version) { throw 'Некорректная ожидаемая версия.' }

    $keyBytes = Read-BoundedReleaseFile $PublicKey 65536
    $keyText = [Text.UTF8Encoding]::new($false, $true).GetString($keyBytes)
    $match = [regex]::Match($keyText, '\A\s*-----BEGIN PUBLIC KEY-----\s*([A-Za-z0-9+/=\r\n]+)\s*-----END PUBLIC KEY-----\s*\z')
    if (-not $match.Success) { throw 'Ожидался публичный ключ PEM в формате SubjectPublicKeyInfo.' }
    $der = ConvertFrom-ReleaseBase64 ([regex]::Replace($match.Groups[1].Value, '\s', ''))
    $fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($der)).ToLowerInvariant()
    Assert-ReleaseText $fingerprint $KeyId 'отпечаток ключа'
    $rsa = [Security.Cryptography.RSA]::Create()
    [int]$consumed = 0
    $rsa.ImportSubjectPublicKeyInfo($der, [ref]$consumed)
    if ($consumed -ne $der.Length -or $rsa.KeySize -lt 3072 -or
        -not [Security.Cryptography.CryptographicOperations]::FixedTimeEquals($der, $rsa.ExportSubjectPublicKeyInfo())) {
        throw 'Требуется ключ RSA не менее 3072 бит в формате SubjectPublicKeyInfo.'
    }

    $envelope = Read-ReleaseJson (Read-BoundedReleaseFile $Manifest 1048576)
    $envelopeFields = @('payload', 'signature')
    Assert-ReleaseObject $envelope.RootElement $envelopeFields $envelopeFields
    $payloadBytes = ConvertFrom-ReleaseBase64 (Get-ReleaseString $envelope.RootElement 'payload')
    $signature = ConvertFrom-ReleaseBase64 (Get-ReleaseString $envelope.RootElement 'signature')
    if (-not $rsa.VerifyData($payloadBytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)) { throw 'Подпись выпуска недействительна.' }

    $payload = Read-ReleaseJson $payloadBytes
    $required = @('schemaVersion', 'product', 'channel', 'version', 'tag', 'revision', 'publishedAt',
        'page', 'notes', 'keyId', 'assets')
    Assert-ReleaseObject $payload.RootElement ($required + 'server') $required
    $release = $payload.RootElement
    if ((Get-ReleaseInteger $release 'schemaVersion') -ne 1) { throw 'Неизвестная версия схемы.' }
    Assert-ReleaseText (Get-ReleaseString $release 'product') 'rokat-client' 'product'
    Assert-ReleaseText (Get-ReleaseString $release 'channel') 'stable' 'channel'
    Assert-ReleaseText (Get-ReleaseString $release 'version') $Version 'version'
    Assert-ReleaseText (Get-ReleaseString $release 'tag') "v$Version" 'tag'
    Assert-ReleaseText (Get-ReleaseString $release 'keyId') $KeyId 'keyId'
    $revision = Get-ReleaseString $release 'revision'
    if (-not [regex]::IsMatch($revision, '\A[0-9a-f]{40}\z')) { throw 'Некорректная ревизия.' }
    Assert-ReleaseText (Get-ReleaseString $release 'page') "https://github.com/rokat-project/rokat-client/releases/tag/v$Version" 'page'
    if ((Get-ReleaseString $release 'notes').Length -gt 65536) { throw 'Описание выпуска слишком длинное.' }
    $published = Get-ReleaseString $release 'publishedAt'
    [DateTimeOffset]$date = [DateTimeOffset]::MinValue
    if (-not [regex]::IsMatch($published, '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,16})?Z\z') -or
        -not [DateTimeOffset]::TryParse($published, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None, [ref]$date) -or $date -gt [DateTimeOffset]::UtcNow.AddMinutes(5)) {
        throw 'Некорректное время публикации.'
    }
    $server = [Text.Json.JsonElement]::new()
    if ($release.TryGetProperty('server', [ref]$server) -and $server.ValueKind -ne [Text.Json.JsonValueKind]::Null) {
        throw 'Метаданные сервера недопустимы для клиента.'
    }
    $assets = $release.GetProperty('assets')
    if ($assets.ValueKind -ne [Text.Json.JsonValueKind]::Array -or $assets.GetArrayLength() -ne 1) {
        throw 'Ожидался один клиентский архив.'
    }
    $asset = $assets[0]
    $assetFields = @('kind', 'os', 'architecture', 'name', 'url', 'size', 'sha256')
    Assert-ReleaseObject $asset $assetFields $assetFields
    Assert-ReleaseText (Get-ReleaseString $asset 'kind') 'client' 'kind'
    Assert-ReleaseText (Get-ReleaseString $asset 'os') 'windows' 'os'
    Assert-ReleaseText (Get-ReleaseString $asset 'architecture') 'x64' 'architecture'
    $name = "Rokat-$Version-$($revision.Substring(0, 7))-win-x64-native-aot.zip"
    Assert-ReleaseText (Get-ReleaseString $asset 'name') $name 'name'
    Assert-ReleaseText (Get-ReleaseString $asset 'url') "https://github.com/rokat-project/rokat-client/releases/download/v$Version/$name" 'url'
    Assert-ReleaseText ([IO.Path]::GetFileName($Archive)) $name 'имя архива'
    $size = Get-ReleaseInteger $asset 'size'
    $hash = Get-ReleaseString $asset 'sha256'
    if ($size -le 0 -or $size -gt 2147483648 -or -not [regex]::IsMatch($hash, '\A[0-9a-f]{64}\z')) {
        throw 'Некорректный размер или хеш архива.'
    }
    $archiveStream = [IO.File]::Open($Archive, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    if ($archiveStream.Length -ne $size) { throw 'Размер архива не совпадает с подписанным.' }
    $actualHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($archiveStream)).ToLowerInvariant()
    Assert-ReleaseText $actualHash $hash 'SHA-256 архива'
    Write-Output "OK. Подпись и архив клиента $Version проверены."
} catch {
    [Console]::Error.WriteLine("Ошибка проверки выпуска клиента. $($_.Exception.Message)")
    exit 1
} finally {
    if ($null -ne $archiveStream) { $archiveStream.Dispose() }
    if ($null -ne $payload) { $payload.Dispose() }
    if ($null -ne $envelope) { $envelope.Dispose() }
    if ($null -ne $rsa) { $rsa.Dispose() }
}
