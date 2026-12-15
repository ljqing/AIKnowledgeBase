namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>Milvus 向量存储（C# SDK 网关）：集合创建、检索、隔离、迁移、维度重建与异常降级。</summary>
public class MilvusVectorStoreTests
{
    [Fact]
    public async Task UpsertAndSearch_CreatesSchemaAndRanksByCosine()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, kb) = await SeedAsync(db, "向量库测试");
        var gateway = new FakeMilvusGateway();
        using var store = new MilvusVectorStore(db, new MilvusOptions
        {
            Endpoint = "http://milvus.test:19530",
            Token = "root:Milvus"
        }, null, gateway);

        await store.UpsertAsync(chunks, new[]
        {
            new float[] { 1, 0, 0 },
            new float[] { 0, 1, 0 },
            new float[] { 0.9f, 0.1f, 0 }
        }, CancellationToken.None);

        Assert.Equal(3, store.Dimensions);
        var auth = MilvusSdkGateway.ResolveAuth("root:Milvus");
        Assert.Equal("root", auth.Username);
        Assert.Equal("Milvus", auth.Password);
        Assert.Null(auth.ApiKey);
        Assert.Equal("zilliz-key", MilvusSdkGateway.ResolveAuth("zilliz-key").ApiKey);
        Assert.Null(MilvusSdkGateway.ResolveAuth("").ApiKey);

        Assert.NotNull(gateway.LastFields);
        Assert.Contains(gateway.LastFields!, f =>
            f.Name == "chunk_id" && f.IsPrimaryKey && !f.IsVector && f.Size == 64);
        Assert.Contains(gateway.LastFields!, f =>
            f.Name == "knowledge_base_id" && !f.IsPrimaryKey && !f.IsVector && f.Size == 64);
        Assert.Contains(gateway.LastFields!, f =>
            f.Name == "document_id" && !f.IsPrimaryKey && !f.IsVector && f.Size == 64);
        Assert.Contains(gateway.LastFields!, f =>
            f.Name == "embedding" && !f.IsPrimaryKey && f.IsVector && f.Size == 3);
        Assert.Equal("embedding", gateway.LastVectorField);
        Assert.Equal("embedding_idx", gateway.LastIndexName);
        Assert.Equal(3, gateway.Entities.Count);

        var hits = await store.SearchAsync(new float[] { 1, 0, 0 }, 3, kb.Id, CancellationToken.None);

        Assert.Equal(3, hits.Count);
        Assert.Equal(chunks[0].Id, hits[0].Chunk.Id);
        Assert.Equal(chunks[2].Id, hits[1].Chunk.Id);
        Assert.Equal(chunks[1].Id, hits[2].Chunk.Id);
        Assert.InRange(hits[0].Score, 0.99, 1.01);
        Assert.True(hits[0].Score > hits[1].Score && hits[1].Score > hits[2].Score);
    }

    [Fact]
    public async Task Search_FiltersByKnowledgeBase()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunksA, kbA) = await SeedAsync(db, "库A");
        var (_, chunksB, kbB) = await SeedAsync(db, "库B");
        var gateway = new FakeMilvusGateway();
        using var store = new MilvusVectorStore(db, new MilvusOptions(), null, gateway);

        await store.UpsertAsync(chunksA.Take(1).ToList(), new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        await store.UpsertAsync(chunksB.Take(1).ToList(), new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);

        var hitsA = await store.SearchAsync(new float[] { 1, 0, 0 }, 5, kbA.Id, CancellationToken.None);
        Assert.Contains(kbA.Id.ToString(), gateway.LastSearchExpression);
        var hitsB = await store.SearchAsync(new float[] { 1, 0, 0 }, 5, kbB.Id, CancellationToken.None);
        Assert.Contains(kbB.Id.ToString(), gateway.LastSearchExpression);

        Assert.Single(hitsA);
        Assert.Equal(chunksA[0].Id, hitsA[0].Chunk.Id);
        Assert.Single(hitsB);
        Assert.Equal(chunksB[0].Id, hitsB[0].Chunk.Id);
    }

    [Fact]
    public async Task Rebuild_MigratesVectorsFromChunksTable()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, kb) = await SeedAsync(db, "迁移测试");

        // 模拟旧版本：只有 SQLite Chunks.Vector，没有 Milvus 集合
        var legacy = new SqliteVectorStore(db);
        await legacy.UpsertAsync(chunks.Take(1).ToList(), new[] { new float[] { 0, 0, 1 } }, CancellationToken.None);

        var gateway = new FakeMilvusGateway();
        using var store = new MilvusVectorStore(db, new MilvusOptions(), null, gateway);
        var migrated = await store.RebuildAsync(CancellationToken.None);

        Assert.Equal(1, migrated);
        Assert.Equal(3, gateway.CollectionDimension);
        var hits = await store.SearchAsync(new float[] { 0, 0, 1 }, 5, kb.Id, CancellationToken.None);
        Assert.Single(hits);
        Assert.InRange(hits[0].Score, 0.99, 1.01);
        Assert.Equal(chunks[0].Id, hits[0].Chunk.Id);
    }

    [Fact]
    public async Task DeleteByDocument_RemovesVectorsFromIndex()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, kb) = await SeedAsync(db, "删除测试");
        var gateway = new FakeMilvusGateway();
        using var store = new MilvusVectorStore(db, new MilvusOptions(), null, gateway);

        await store.UpsertAsync(chunks.Take(1).ToList(), new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        Assert.Single(await store.SearchAsync(new float[] { 1, 0, 0 }, 5, kb.Id, CancellationToken.None));

        await store.DeleteByDocumentAsync(chunks[0].DocumentId, CancellationToken.None);

        Assert.Empty(await store.SearchAsync(new float[] { 1, 0, 0 }, 5, kb.Id, CancellationToken.None));
        Assert.Empty(gateway.Entities);
    }

    [Fact]
    public async Task DimensionChange_RebuildsCollectionAutomatically()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, kb) = await SeedAsync(db, "维度测试");
        var gateway = new FakeMilvusGateway();
        using var store = new MilvusVectorStore(db, new MilvusOptions(), null, gateway);

        var only = chunks.Take(1).ToList();
        await store.UpsertAsync(only, new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        Assert.Equal(3, store.Dimensions);
        Assert.Equal(3, gateway.CollectionDimension);

        await store.UpsertAsync(only, new[] { new float[] { 1, 0, 0, 0 } }, CancellationToken.None);
        Assert.Equal(4, store.Dimensions);
        Assert.Equal(4, gateway.CollectionDimension);

        var hits = await store.SearchAsync(new float[] { 1, 0, 0, 0 }, 5, kb.Id, CancellationToken.None);
        Assert.Single(hits);
        Assert.InRange(hits[0].Score, 0.99, 1.01);
    }

    [Fact]
    public async Task DeleteByDocument_WhenMilvusUnavailable_StillClearsLocalVectors()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, _) = await SeedAsync(db, "离线删除测试");
        var gateway = new FakeMilvusGateway();
        using var store = new MilvusVectorStore(db, new MilvusOptions(), null, gateway);

        await store.UpsertAsync(chunks.Take(1).ToList(), new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        gateway.Available = false;

        await store.DeleteByDocumentAsync(chunks[0].DocumentId, CancellationToken.None);

        using var cmd = db.Connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Chunks WHERE DocumentId = $d AND Vector IS NOT NULL;";
        cmd.Parameters.AddWithValue("$d", chunks[0].DocumentId.ToString());
        Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public async Task Search_WhenMilvusUnavailable_ThrowsReadableError()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, kb) = await SeedAsync(db, "离线检索测试");
        var gateway = new FakeMilvusGateway { Available = false };
        using var store = new MilvusVectorStore(db, new MilvusOptions
        {
            Endpoint = "http://milvus.test:19530"
        }, null, gateway);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SearchAsync(new float[] { 1, 0, 0 }, 5, kb.Id, CancellationToken.None));
        Assert.Contains("http://milvus.test:19530", ex.Message);
    }

    private static async Task<(SqliteDocumentStore Store, List<TextChunk> Chunks, KnowledgeBase Kb)> SeedAsync(
        AppDbContext db, string name)
    {
        var store = new SqliteDocumentStore(db);
        var kb = new KnowledgeBase { Name = name };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);

        var doc = new Document { KnowledgeBaseId = kb.Id, FileName = name + ".txt", FilePath = name + ".txt" };
        await store.CreateDocumentAsync(doc, CancellationToken.None);

        var chunks = new List<TextChunk>
        {
            new()
            {
                DocumentId = doc.Id, KnowledgeBaseId = kb.Id,
                Content = name + " 第一段内容", DocumentName = doc.FileName, SourceLocation = "段落 1"
            },
            new()
            {
                DocumentId = doc.Id, KnowledgeBaseId = kb.Id,
                Content = name + " 第二段内容", DocumentName = doc.FileName, SourceLocation = "段落 2"
            },
            new()
            {
                DocumentId = doc.Id, KnowledgeBaseId = kb.Id,
                Content = name + " 第三段内容", DocumentName = doc.FileName, SourceLocation = "段落 3"
            }
        };
        await store.ReplaceChunksAsync(doc.Id, kb.Id, chunks, CancellationToken.None);
        return (store, chunks, kb);
    }

    private sealed class FakeMilvusGateway : IMilvusGateway
    {
        public bool Available { get; set; } = true;
        public IReadOnlyList<MilvusFieldSpec>? LastFields { get; private set; }
        public string? LastVectorField { get; private set; }
        public string? LastIndexName { get; private set; }
        public string LastSearchExpression { get; private set; } = "";
        public int? CollectionDimension { get; private set; }
        public bool Loaded { get; private set; }
        public Dictionary<string, Entry> Entities { get; } = new(StringComparer.Ordinal);

        public sealed record Entry(string Id, string KnowledgeBaseId, string DocumentId, float[] Vector);

        public Task<bool> HasCollectionAsync(string collection, CancellationToken ct)
        {
            EnsureAvailable();
            return Task.FromResult(CollectionDimension.HasValue);
        }

        public Task CreateCollectionAsync(
            string collection,
            IReadOnlyList<MilvusFieldSpec> fields,
            string vectorField,
            string indexName,
            CancellationToken ct)
        {
            EnsureAvailable();
            LastFields = fields;
            LastVectorField = vectorField;
            LastIndexName = indexName;
            var vectorFieldSpec = fields.First(f => f.IsVector);
            CollectionDimension = vectorFieldSpec.Size;
            Loaded = false;
            Entities.Clear();
            return Task.CompletedTask;
        }

        public Task<int> DescribeDimensionAsync(string collection, string vectorField, CancellationToken ct)
        {
            EnsureAvailable();
            return Task.FromResult(CollectionDimension ?? 0);
        }

        public Task LoadCollectionAsync(string collection, CancellationToken ct)
        {
            EnsureAvailable();
            Loaded = true;
            return Task.CompletedTask;
        }

        public Task DropCollectionAsync(string collection, CancellationToken ct)
        {
            EnsureAvailable();
            CollectionDimension = null;
            Loaded = false;
            Entities.Clear();
            return Task.CompletedTask;
        }

        public Task UpsertAsync(string collection, IReadOnlyList<MilvusVectorRow> rows, CancellationToken ct)
        {
            EnsureAvailable();
            if (CollectionDimension is not int dimension)
                throw new InvalidOperationException("collection not found");
            foreach (var row in rows)
            {
                if (row.Vector.Length != dimension)
                    throw new InvalidOperationException("dimension mismatch");
                Entities[row.ChunkId] = new Entry(
                    row.ChunkId, row.KnowledgeBaseId, row.DocumentId, row.Vector);
            }
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string collection, string expression, CancellationToken ct)
        {
            EnsureAvailable();
            if (CollectionDimension is null) throw new InvalidOperationException("collection not found");
            List<string> remove;
            if (expression.Contains("chunk_id in ["))
            {
                remove = Entities.Values
                    .Where(e => expression.Contains("\"" + e.Id + "\""))
                    .Select(e => e.Id)
                    .ToList();
            }
            else if (expression.Contains("document_id =="))
            {
                var documentId = QuotedValue(expression);
                remove = Entities.Values
                    .Where(e => e.DocumentId == documentId)
                    .Select(e => e.Id)
                    .ToList();
            }
            else
            {
                remove = new List<string>();
            }

            foreach (var id in remove) Entities.Remove(id);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MilvusSearchHit>> SearchAsync(
            string collection,
            string vectorField,
            float[] query,
            int topK,
            string? expression,
            CancellationToken ct)
        {
            EnsureAvailable();
            if (CollectionDimension is not int dimension)
                throw new InvalidOperationException("collection not found");
            if (query.Length != dimension) throw new InvalidOperationException("dimension mismatch");

            LastSearchExpression = expression ?? "";
            IEnumerable<Entry> candidates = Entities.Values;
            if (LastSearchExpression.Contains("knowledge_base_id =="))
            {
                var kbId = QuotedValue(LastSearchExpression);
                candidates = candidates.Where(e => e.KnowledgeBaseId == kbId);
            }

            IReadOnlyList<MilvusSearchHit> hits = candidates
                .Select(e => new MilvusSearchHit(e.Id, (float)Cosine(query, e.Vector)))
                .OrderByDescending(h => h.Score)
                .Take(topK)
                .ToList();
            return Task.FromResult(hits);
        }

        public void Dispose()
        {
        }

        private void EnsureAvailable()
        {
            if (!Available) throw new HttpRequestException("connection refused");
        }

        private static string? QuotedValue(string filter)
        {
            var start = filter.IndexOf('"');
            if (start < 0) return null;
            var end = filter.IndexOf('"', start + 1);
            return end < 0 ? null : filter.Substring(start + 1, end - start - 1);
        }

        private static double Cosine(float[] a, float[] b)
        {
            double dot = 0, normA = 0, normB = 0;
            for (var i = 0; i < a.Length; i++)
            {
                dot += a[i] * b[i];
                normA += a[i] * a[i];
                normB += b[i] * b[i];
            }
            if (normA == 0 || normB == 0) return 0;
            return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
        }
    }
}
