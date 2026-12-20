using Xunit;

// 测试之间共享静态状态（AppState 单例的活动分组、AppPaths 的数据目录覆盖等），并行会互相干扰；
// 全部用例合计只跑几秒，串行最简单也最确定
[assembly: CollectionBehavior(DisableTestParallelization = true)]
