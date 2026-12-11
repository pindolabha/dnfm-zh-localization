param(
    [Parameter(Mandatory)] [string] $InputFile,
    [Parameter(Mandatory)] [string] $OutputFile
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime

$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
$null = [Windows.Storage.Streams.IRandomAccessStreamWithContentType, Windows.Storage.Streams, ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
$null = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType=WindowsRuntime]
$language = [Windows.Globalization.Language, Windows.Globalization, ContentType=WindowsRuntime]::new('ko')
$ocr = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]::TryCreateFromLanguage($language)
if ($null -eq $ocr) { throw 'Install the Korean Optical Character Recognition language capability in Windows.' }

$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Count -eq 1
} | Where-Object { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1

function Wait-WinRT($operation, [type] $type) {
    $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
    $task.GetAwaiter().GetResult()
}

$jobs = ConvertFrom-Json -InputObject (Get-Content -LiteralPath $InputFile -Raw -Encoding UTF8)
$results = @(foreach ($job in $jobs) {
    $stream = $null
    $bitmap = $null
    try {
        $file = Wait-WinRT ([Windows.Storage.StorageFile]::GetFileFromPathAsync($job.path)) ([Windows.Storage.StorageFile])
        $stream = Wait-WinRT ($file.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType])
        $decoder = Wait-WinRT ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        if ([math]::Max($decoder.PixelWidth, $decoder.PixelHeight) -gt [Windows.Media.Ocr.OcrEngine]::MaxImageDimension) {
            throw 'PNG exceeds the Windows OCR size limit.'
        }
        $bitmap = Wait-WinRT ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
        $result = Wait-WinRT ($ocr.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
        $lines = @(foreach ($line in $result.Lines) {
            $left = $top = [double]::PositiveInfinity
            $right = $bottom = [double]::NegativeInfinity
            $words = @(foreach ($word in $line.Words) {
                $r = $word.BoundingRect
                $wordRight = $r.X + $r.Width
                $wordBottom = $r.Y + $r.Height
                $left = [math]::Min($left, $r.X)
                $top = [math]::Min($top, $r.Y)
                $right = [math]::Max($right, $wordRight)
                $bottom = [math]::Max($bottom, $wordBottom)
                @{ text = $word.Text; box = @($r.X, $r.Y, $wordRight, $wordBottom) }
            })
            if ($words.Count -eq 0) { continue }
            @{ text = $line.Text; box = @($left, $top, $right, $bottom); words = $words }
        })
        @{ id = $job.id; lines = $lines }
    } catch {
        @{ id = $job.id; error = $_.Exception.GetBaseException().Message }
    } finally {
        if ($null -ne $bitmap) { $bitmap.Dispose() }
        if ($null -ne $stream) { $stream.Dispose() }
    }
})
[IO.File]::WriteAllText($OutputFile, (ConvertTo-Json -InputObject $results -Depth 6), (New-Object Text.UTF8Encoding($false)))
