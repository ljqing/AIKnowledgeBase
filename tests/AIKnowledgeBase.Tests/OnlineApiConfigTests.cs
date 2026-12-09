namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Infrastructure.Security;
using Xunit;

public class OnlineApiConfigTests
{
    [Fact]
    public async Task CredentialStore_ShouldRoundTripAndIsolate()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aikb-cred-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new CredentialStore(dir);
            await store.SaveAsync("provider:a:apikey", "sk-secret-a", CancellationToken.None);

            Assert.Equal("sk-secret-a", await store.GetAsync("provider:a:apikey", CancellationToken.None));
            Assert.Null(await store.GetAsync("provider:b:apikey", CancellationToken.None));

            await store.DeleteAsync("provider:a:apikey", CancellationToken.None);
            Assert.Null(await store.GetAsync("provider:a:apikey", CancellationToken.None));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OnlineApiService_ShouldPersistConfigAndEncryptedKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aikb-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var db = new AppDbContext(":memory:"))
            {
                var store = new SqliteProviderConfigStore(db);
                var service = new OnlineApiService(store, new CredentialStore(dir));

                var config = new ProviderConfig
                {
                    ProviderType = "OpenAI",
                    DisplayName = "DeepSeek",
                    BaseUrl = "https://api.deepseek.com/v1",
                    DefaultModel = "deepseek-chat",
                    IsDefault = true
                };
                await service.SaveAsync(config, "sk-test-key", CancellationToken.None);

                var (loaded, apiKey) = await service.LoadDefaultAsync(CancellationToken.None);
                Assert.NotNull(loaded);
                Assert.Equal("https://api.deepseek.com/v1", loaded!.BaseUrl);
                Assert.Equal("deepseek-chat", loaded.DefaultModel);
                Assert.StartsWith("provider:", loaded.ApiKeyEncrypted!);
                Assert.DoesNotContain("sk-test-key", loaded.ApiKeyEncrypted!); // 不存明文
                Assert.Equal("sk-test-key", apiKey);

                // 再保存另一个默认，旧的应被清默认
                var other = new ProviderConfig
                {
                    ProviderType = "OpenAI",
                    DisplayName = "Moonshot",
                    BaseUrl = "https://api.moonshot.cn/v1",
                    IsDefault = true
                };
                await service.SaveAsync(other, null, CancellationToken.None);
                var all = await store.ListAsync(CancellationToken.None);
                Assert.Equal(2, all.Count);
                Assert.Single(all, c => c.IsDefault);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Test_ShouldRejectInvalidUrl()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aikb-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var db = new AppDbContext(":memory:"))
            {
                var service = new OnlineApiService(
                    new SqliteProviderConfigStore(db), new CredentialStore(dir));
                var bad = await service.TestAsync("not-a-url", null, CancellationToken.None);
                Assert.False(bad.Ok);
                Assert.Contains("合法", bad.Message);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
