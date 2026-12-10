// 文案语言（Texts.Culture）是进程级全局状态：LocalizationTests 会切换语言，
// 而工具/编排等用例断言的是中文输出。并行执行会让两者互相踩踏，出现随机失败，
// 因此这里关闭测试并行，保证每次运行结果稳定（全量用例总时长仍在秒级）。
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]