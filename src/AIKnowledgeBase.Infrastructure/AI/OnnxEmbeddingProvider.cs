namespace AIKnowledgeBase.Infrastructure.AI.Onnx;

using System.Net.Http;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

/// <summary>
/// 内置离线 Embedding：ONNX Runtime + bge-small-zh-v1.5（int8 量化，约 23MB）。
/// 不依赖 Ollama 或任何外部服务，首次使用时从镜像下载模型与词表到本地模型目录。
/// 取 [CLS] 向量并做 L2 归一化，与 bge 系列官方用法一致。
/// </summary>
public sealed class OnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    public const string ModelFileName = "model_quantized.onnx";
    public const string VocabFileName = "vocab.txt";
    private const string ModelUrl =
        "https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/main/onnx/model_quantized.onnx";
    private const string VocabUrl =
        "https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/main/vocab.txt";

    /// <summary>单条最长 token 数（含 [CLS]/[SEP]），512 是 bge-small-zh 的上限。</summary>
    private const int MaxSequenceLength = 512;
    /// <summary>每次推理的文本条数，控制内存峰值。</summary>
    private const int BatchSize = 8;

    private readonly string _modelDirectory;
    private readonly IAppLogger _log;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _initGate = new(1, 1);

    private InferenceSession? _session;
    private BertWordPieceTokenizer? _tokenizer;
    private int _dimensions;

    public EmbeddingKind Kind => EmbeddingKind.Onnx;

    /// <summary>模型目录（含 .onnx 与 vocab.txt）。</summary>
    public string ModelDirectory => _modelDirectory;

    /// <summary>是否已加载成功（未加载时首次调用会自动准备文件）。</summary>
    public bool IsReady => _session is not null;

    /// <summary>向量维度；未推理过时为 0。</summary>
    public int Dimensions => _dimensions;

    public OnnxEmbeddingProvider(string modelDirectory, IAppLogger? logger = null, HttpClient? http = null)
    {
        if (string.IsNullOrWhiteSpace(modelDirectory))
            throw new ArgumentException("model directory is required", nameof(modelDirectory));

        _modelDirectory = modelDirectory;
        _log = logger ?? NullAppLogger.Instance;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    public async Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
    {
        var list = texts as IReadOnlyList<string> ?? texts.ToList();
        if (list.Count == 0) return Array.Empty<float[]>();

        await EnsureReadyAsync(ct);

        var result = new float[list.Count][];
        for (var start = 0; start < list.Count; start += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var slice = new List<string>(Math.Min(BatchSize, list.Count - start));
            for (var i = start; i < Math.Min(start + BatchSize, list.Count); i++)
                slice.Add(list[i] ?? "");

            var vectors = await Task.Run(() => RunBatch(slice), ct);
            for (var i = 0; i < vectors.Length; i++)
                result[start + i] = vectors[i];
        }

        return result;
    }

    /// <summary>首次调用：缺文件先下载，再建会话、读词表。并发调用只会初始化一次。</summary>
    private async Task EnsureReadyAsync(CancellationToken ct)
    {
        if (_session is not null) return;

        await _initGate.WaitAsync(ct);
        try
        {
            if (_session is not null) return;

            await EnsureModelFilesAsync(ct);

            var tokenizer = BertWordPieceTokenizer.FromFile(Path.Combine(_modelDirectory, VocabFileName));
            InferenceSession session;
            try
            {
                session = await Task.Run(
                    () => new InferenceSession(Path.Combine(_modelDirectory, ModelFileName)), ct);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    Texts.Format("onnx.sessionFailed", ex.Message), ex);
            }

            _tokenizer = tokenizer;
            _session = session;
            _log.Info("Embedding", Texts.Format("log.embedding.onnxReady",
                ModelFileName, string.Join("/", session.InputMetadata.Keys)));
        }
        finally
        {
            _initGate.Release();
        }
    }

    private async Task EnsureModelFilesAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_modelDirectory);
        // 模型 ~23MB、词表 ~110KB；用最小字节数判断是否为完整文件，避免半截文件被当成可用
        await EnsureFileAsync(ModelUrl, ModelFileName, 5L * 1024 * 1024, ct);
        await EnsureFileAsync(VocabUrl, VocabFileName, 50L * 1024, ct);
    }

    private async Task EnsureFileAsync(string url, string fileName, long minBytes, CancellationToken ct)
    {
        var target = Path.Combine(_modelDirectory, fileName);
        if (File.Exists(target) && new FileInfo(target).Length >= minBytes) return;

        _log.Info("Embedding", Texts.Format("onnx.downloading", fileName));
        var temp = target + ".part";
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(Texts.Format(
                    "onnx.downloadFailed", fileName, (int)response.StatusCode));

            await using (var stream = File.Create(temp))
            {
                await response.Content.CopyToAsync(stream, ct);
            }

            if (new FileInfo(temp).Length < minBytes)
                throw new InvalidOperationException(Texts.Format("onnx.downloadFailed", fileName, 0));

            File.Move(temp, target, overwrite: true);
            _log.Info("Embedding", Texts.Format("log.embedding.downloaded", fileName,
                Math.Round(new FileInfo(target).Length / 1024d / 1024d, 1)));
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* 临时文件清理失败不影响主流程 */ }
            }
        }
    }

    /// <summary>一批文本的前向推理：右填充到批内最长，输出后取 [CLS] 做 L2 归一化。</summary>
    private float[][] RunBatch(IReadOnlyList<string> batch)
    {
        var session = _session ?? throw new InvalidOperationException(Texts.Get("onnx.sessionFailed"));
        var tokenizer = _tokenizer ?? throw new InvalidOperationException(Texts.Get("onnx.sessionFailed"));

        var encoded = new int[batch.Count][];
        var maxLength = 2;
        for (var i = 0; i < batch.Count; i++)
        {
            encoded[i] = tokenizer.Encode(batch[i], MaxSequenceLength);
            maxLength = Math.Max(maxLength, encoded[i].Length);
        }

        var ids = new DenseTensor<long>(new[] { batch.Count, maxLength });
        var mask = new DenseTensor<long>(new[] { batch.Count, maxLength });
        var types = new DenseTensor<long>(new[] { batch.Count, maxLength });

        for (var i = 0; i < batch.Count; i++)
        {
            var row = encoded[i];
            for (var j = 0; j < maxLength; j++)
            {
                var isReal = j < row.Length;
                ids[i, j] = isReal ? row[j] : 0;
                mask[i, j] = isReal ? 1 : 0;
                types[i, j] = 0;
            }
        }

        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor("input_ids", ids),
            NamedOnnxValue.CreateFromTensor("attention_mask", mask)
        };
        if (session.InputMetadata.ContainsKey("token_type_ids"))
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", types));

        using var outputs = session.Run(inputs);
        var hidden = outputs.FirstOrDefault(o => o.Name == "last_hidden_state") ?? outputs.First();

        var tensor = hidden.AsTensor<float>();
        var dim = tensor.Dimensions[2];
        var vectors = new float[batch.Count][];
        for (var i = 0; i < batch.Count; i++)
        {
            var vector = new float[dim];
            for (var d = 0; d < dim; d++)
                vector[d] = tensor[i, 0, d];

            Normalize(vector);
            vectors[i] = vector;
        }

        _dimensions = dim;
        return vectors;
    }

    private static void Normalize(float[] vector)
    {
        double sum = 0;
        foreach (var v in vector) sum += v * v;
        var norm = Math.Sqrt(sum);
        if (norm <= 1e-12) return;
        var scale = (float)(1.0 / norm);
        for (var i = 0; i < vector.Length; i++)
            vector[i] *= scale;
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _initGate.Dispose();
    }
}