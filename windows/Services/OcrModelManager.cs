using System.IO;
using System.Net.Http;
using System.Text;
using SnapBeam.Models;

namespace SnapBeam.Services;

/// <summary>
/// Manages local official PaddlePaddle PP-OCRv6 Small (Chinese Simplified/Traditional, Japanese,
/// English, 40+ Latin languages, full punctuation &amp; handwriting — 18,708 chars) fused with
/// PP-OCRv5 Korean (all 11,172 Hangul syllables + English).
/// Total pack size is only ~49 MB with automatic on-demand download &amp; mirror fallback.
/// </summary>
public sealed class OcrModelManager
{
    public sealed record ModelFileSpec(
        string FileName,
        string PrimaryUrl,
        string MirrorUrl,
        long MinExpectedBytes,
        bool IsRequiredForKoreanOnly = false,
        bool ParseYamlDict = false);

    public const string DetFileName = "PP-OCRv6_det_small.onnx";
    public const string ClsFileName = "PP-LCNet_x1_0_textline_ori.onnx";
    public const string RecV6FileName = "PP-OCRv6_rec_small.onnx";
    public const string DictV6FileName = "ppocrv6_small_dict.txt";
    public const string RecKoreanFileName = "korean_PP-OCRv5_rec_mobile.onnx";
    public const string DictKoreanFileName = "ppocrv5_korean_dict.txt";

    public static readonly ModelFileSpec[] RequiredFiles =
    [
        new(
            DetFileName,
            "https://huggingface.co/PaddlePaddle/PP-OCRv6_small_det_onnx/resolve/main/inference.onnx",
            "https://hf-mirror.com/PaddlePaddle/PP-OCRv6_small_det_onnx/resolve/main/inference.onnx",
            6_000_000),
        new(
            ClsFileName,
            "https://huggingface.co/monkt/paddleocr-onnx/resolve/main/preprocessing/textline-orientation/PP-LCNet_x1_0_textline_ori.onnx",
            "https://hf-mirror.com/monkt/paddleocr-onnx/resolve/main/preprocessing/textline-orientation/PP-LCNet_x1_0_textline_ori.onnx",
            4_000_000),
        new(
            RecV6FileName,
            "https://huggingface.co/PaddlePaddle/PP-OCRv6_small_rec_onnx/resolve/main/inference.onnx",
            "https://hf-mirror.com/PaddlePaddle/PP-OCRv6_small_rec_onnx/resolve/main/inference.onnx",
            14_000_000),
        new(
            DictV6FileName,
            "https://huggingface.co/PaddlePaddle/PP-OCRv6_small_rec_onnx/resolve/main/inference.yml",
            "https://hf-mirror.com/PaddlePaddle/PP-OCRv6_small_rec_onnx/resolve/main/inference.yml",
            40_000,
            ParseYamlDict: true),
        new(
            RecKoreanFileName,
            "https://huggingface.co/monkt/paddleocr-onnx/resolve/main/languages/korean/rec.onnx",
            "https://hf-mirror.com/monkt/paddleocr-onnx/resolve/main/languages/korean/rec.onnx",
            8_000_000,
            IsRequiredForKoreanOnly: true),
        new(
            DictKoreanFileName,
            "https://huggingface.co/monkt/paddleocr-onnx/resolve/main/languages/korean/dict.txt",
            "https://hf-mirror.com/monkt/paddleocr-onnx/resolve/main/languages/korean/dict.txt",
            25_000,
            IsRequiredForKoreanOnly: true),
    ];

    public string ModelsDirectory { get; }

    public OcrModelManager(string? baseDirectory = null)
    {
        var root = baseDirectory ?? AppContext.BaseDirectory;
        ModelsDirectory = Path.Combine(root, "models", "ocr");
    }

    public string GetPath(string fileName) => Path.Combine(ModelsDirectory, fileName);

    public bool IsCoreReady() =>
        RequiredFiles.Where(f => !f.IsRequiredForKoreanOnly).All(IsFileValid);

    public bool IsKoreanReady() =>
        RequiredFiles.Where(f => f.IsRequiredForKoreanOnly).All(IsFileValid);

    public bool IsAllReady() => RequiredFiles.All(IsFileValid);

    public bool IsFileValid(ModelFileSpec spec)
    {
        var path = GetPath(spec.FileName);
        if (!File.Exists(path)) return false;
        try
        {
            return new FileInfo(path).Length >= spec.MinExpectedBytes;
        }
        catch
        {
            return false;
        }
    }

    public string GetStatusSummary()
    {
        if (IsAllReady())
        {
            long totalBytes = RequiredFiles.Sum(f =>
            {
                var p = GetPath(f.FileName);
                return File.Exists(p) ? new FileInfo(p).Length : 0L;
            });
            return $"已就绪 · PP-OCRv6 + 韩语高精度模型包（中/日/韩/英 + 手写 · {totalBytes / 1024.0 / 1024.0:F0} MB）";
        }
        if (IsCoreReady())
            return "核心模型已就绪（缺少韩语扩展模型，点击下载补全）";
        return "尚未下载 OCR 模型（约 49 MB，首次使用点击即可自动下载）";
    }

    public async Task EnsureModelsDownloadedAsync(
        IProgress<OcrDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(ModelsDirectory);
        var missing = RequiredFiles.Where(f => !IsFileValid(f)).ToList();
        if (missing.Count == 0)
        {
            progress?.Report(new OcrDownloadProgress("", RequiredFiles.Length, RequiredFiles.Length, 100, "OCR 模型已就绪"));
            return;
        }

        using var handler = new HttpClientHandler
        {
            UseProxy = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        using var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SnapBeam/1.0");

        for (int i = 0; i < missing.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var spec = missing[i];
            var dest = GetPath(spec.FileName);
            var tmp = dest + ".part";

            Exception? lastError = null;
            foreach (var url in new[] { spec.PrimaryUrl, spec.MirrorUrl })
            {
                try
                {
                    await DownloadSingleFileAsync(http, url, tmp, spec, i, missing.Count, progress, ct);

                    if (spec.ParseYamlDict)
                    {
                        var extracted = ExtractCharacterDictFromYaml(tmp);
                        await File.WriteAllTextAsync(dest, extracted, new UTF8Encoding(false), ct);
                        TryDelete(tmp);
                    }
                    else
                    {
                        if (new FileInfo(tmp).Length < spec.MinExpectedBytes)
                            throw new IOException($"Downloaded file '{spec.FileName}' is smaller than expected.");
                        File.Move(tmp, dest, overwrite: true);
                    }

                    if (new FileInfo(dest).Length < spec.MinExpectedBytes)
                        throw new IOException($"Prepared file '{spec.FileName}' is smaller than expected.");

                    lastError = null;
                    break;
                }
                catch (OperationCanceledException)
                {
                    TryDelete(tmp);
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    TryDelete(tmp);
                }
            }

            if (lastError is not null)
                throw new IOException($"模型 {spec.FileName} 下载失败：{lastError.Message}", lastError);
        }

        progress?.Report(new OcrDownloadProgress("", missing.Count, missing.Count, 100, "全部模型下载完成"));
    }

    public static string ExtractCharacterDictFromYaml(string yamlPath)
    {
        var lines = File.ReadAllLines(yamlPath, Encoding.UTF8);
        var sb = new StringBuilder();
        bool inDict = false;

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (!inDict)
            {
                if (trimmed.StartsWith("character_dict:", StringComparison.Ordinal))
                    inDict = true;
                continue;
            }

            if (raw.StartsWith("  -", StringComparison.Ordinal) || raw.StartsWith("    -", StringComparison.Ordinal))
            {
                int dashIdx = raw.IndexOf('-');
                string val = raw[(dashIdx + 1)..].Trim();
                if (val.Length >= 2 && ((val[0] == '\'' && val[^1] == '\'') || (val[0] == '"' && val[^1] == '"')))
                {
                    char quote = val[0];
                    val = val[1..^1];
                    if (quote == '\'')
                        val = val.Replace("''", "'");
                    else
                        val = val.Replace("\\\"", "\"").Replace("\\\\", "\\");
                }
                sb.Append(val).Append('\n');
            }
            else if (raw.Length > 0 && !char.IsWhiteSpace(raw[0]))
            {
                break;
            }
        }

        return sb.ToString();
    }

    private static async Task DownloadSingleFileAsync(
        HttpClient http,
        string url,
        string tempPath,
        ModelFileSpec spec,
        int index,
        int totalFiles,
        IProgress<OcrDownloadProgress>? progress,
        CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? spec.MinExpectedBytes;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long downloaded = 0;
        long lastReportMs = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            downloaded += read;

            if (sw.ElapsedMilliseconds - lastReportMs >= 120 || downloaded >= totalBytes)
            {
                lastReportMs = sw.ElapsedMilliseconds;
                double fileFrac = totalBytes > 0 ? Math.Clamp((double)downloaded / totalBytes, 0, 1) : 0;
                double overall = ((index + fileFrac) / totalFiles) * 100.0;
                string status = $"正在下载模型 ({index + 1}/{totalFiles}) {spec.FileName} · {downloaded / 1024.0 / 1024.0:F1} MB";
                progress?.Report(new OcrDownloadProgress(spec.FileName, index + 1, totalFiles, overall, status));
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
