namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.AI.Onnx;
using AIKnowledgeBase.Infrastructure.Parsing;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>内置离线 Embedding：分词器行为 + 真实模型推理（模型存在时）。</summary>
public class OnnxEmbeddingTests
{
    private static BertWordPieceTokenizer BuildTokenizer()
        => new(new[]
        {
            "[PAD]", "[UNK]", "[CLS]", "[SEP]",
            "中", "文", "知", "识", "库", "的", "文", "本",
            "##档", "##案", "hello", "world", "##s", ",", "。"
        });

    [Fact]
    public void Tokenizer_WrapsWithClsAndSep_AndSplitsChineseByChar()
    {
        var tokenizer = BuildTokenizer();
        var ids = tokenizer.Encode("中文知识库", maxLength: 32);

        Assert.Equal(2, ids.First());     // [CLS] 在测试词表里的下标
        Assert.Equal(3, ids.Last());      // [SEP]
        // 5 个汉字 + 两个特殊符号
        Assert.Equal(7, ids.Length);
    }

    [Fact]
    public void Tokenizer_UsesWordPieceContinuation_AndUnknownFallback()
    {
        var tokenizer = BuildTokenizer();
        var ids = tokenizer.Encode("worlds", maxLength: 16);
        // world + ##s：词首词 + 续接片段都在词表内，不应退化成 [UNK]
        Assert.DoesNotContain(1, ids);
        Assert.Equal(4, ids.Length);   // [CLS] world ##s [SEP]

        var unknown = tokenizer.Encode("zzz", maxLength: 16);
        Assert.Contains(1, unknown);     // 未登录词退 [UNK]
    }

    [Fact]
    public void Tokenizer_RespectsMaxLength()
    {
        var tokenizer = BuildTokenizer();
        // 汉字会被拆成单字，长度必须被 maxLength 卡住（含两个特殊符号）
        var ids = tokenizer.Encode(string.Concat(Enumerable.Repeat("中文知识库", 20)), maxLength: 10);
        Assert.Equal(10, ids.Length);
        Assert.Equal(3, ids.Last());
    }

    /// <summary>真实模型推理：模型文件存在才校验（模型由首次使用时下载到本地模型目录）。</summary>
    [Fact]
    public async Task Provider_ProducesNormalizedVectors_AndRanksRelatedTextCloser()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AIKnowledgeBase", "models", "bge-small-zh");
        if (!File.Exists(Path.Combine(dir, OnnxEmbeddingProvider.ModelFileName)))
            return; // 本机没下载模型时跳过，避免测试依赖网络

        using var provider = new OnnxEmbeddingProvider(dir);
        var vectors = await provider.EmbedAsync(new[]
        {
            "小学语文四年级下册的课文目录",
            "语文教材四年级下册课文有哪些",
            "向量数据库的近似最近邻检索"
        }, CancellationToken.None);

        Assert.Equal(3, vectors.Length);
        Assert.All(vectors, v => Assert.Equal(vectors[0].Length, v.Length));
        Assert.True(vectors[0].Length >= 256, "bge-small-zh 的向量维度应不小于 256");

        var norm = Math.Sqrt(vectors[0].Sum(v => v * v));
        Assert.InRange(norm, 0.99, 1.01);

        Assert.True(Cosine(vectors[0], vectors[1]) > Cosine(vectors[0], vectors[2]),
            "同主题句子的相似度应高于跨主题句子");
        Assert.True(provider.Dimensions > 0);
    }

    /// <summary>
    /// 端到端：用内置 Embedding 索引文档 → 分块写满向量 → 检索走向量召回（不再降级）。
    /// 模型不存在时跳过。
    /// </summary>
    [Fact]
    public async Task Indexing_WithOnnxEmbedding_WritesVectorsForEveryChunk()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AIKnowledgeBase", "models", "bge-small-zh");
        if (!File.Exists(Path.Combine(dir, OnnxEmbeddingProvider.ModelFileName)))
            return;

        using var db = new AppDbContext(":memory:");
        using var provider = new OnnxEmbeddingProvider(dir);
        var store = new SqliteDocumentStore(db);
        var vectors = new SqliteVectorStore(db);
        var indexing = new IndexingService(
            new CompositeDocumentParser(), new TextChunker(), store, vectors,
            embedding: provider,
            options: new ChunkOptions { MaxTokens = 128, OverlapTokens = 20 });
        var retrieval = new RetrievalService(vectors, store, provider, topK: 3);

        var kb = new KnowledgeBase { Name = "向量库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);

        var path = Path.Combine(Path.GetTempPath(), $"kb-onnx-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path,
            "人工智能伦理准则包括公平性、透明性与隐私保护。\n\n机器学习模型需要大量训练数据。");
        try
        {
            var doc = await indexing.IndexAsync(path, kb.Id, ct: CancellationToken.None);

            Assert.Equal(DocumentStatus.Indexed, doc.Status);
            Assert.Null(doc.ErrorMessage);      // 向量化成功，不应留降级提示
            Assert.True(doc.ChunkCount > 0);

            // 所有分块都拿到了向量
            Assert.Empty(await store.ListChunksMissingVectorAsync(100, CancellationToken.None));

            var result = await retrieval.RetrieveAsync("人工智能伦理",
                new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id }, TopK = 3 }, CancellationToken.None);
            Assert.NotEmpty(result);
        }
        finally
        {
            File.Delete(path);
            db.Dispose();
        }
    }

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb) + 1e-12);
    }
}
