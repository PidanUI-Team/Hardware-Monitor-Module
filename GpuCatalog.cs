namespace MonitorModule;

/// <summary>
/// GPU 适配器目录的统一展示口径：菜单、下拉与错误报告共用，
/// 避免各处自行判断"降级卡"导致同一台机器显示结果不一致。
/// </summary>
public static class GpuCatalog
{
    /// <summary>
    /// 从完整目录里挑出可展示的适配器索引：
    /// - 名字唯一的卡一律保留（"暂时没有引擎实例"不等于降级，空闲的正常卡也会这样）；
    /// - 同名组只保留曾给出有效读数的卡，过滤掉在采样中恒为 null 的降级卡；
    /// - 整组都还没数据时先全留，等采样稳定再收敛。
    /// 索引保持目录原值，可直接对应采样数组与配置。
    /// </summary>
    public static IReadOnlyList<int> GetUsableIndices(
        IReadOnlyList<string> names, IReadOnlyCollection<int> activeIndices)
    {
        HashSet<int> active = activeIndices.ToHashSet();
        var usable = new List<int>(names.Count);

        var groups = names.Select((name, index) => (Name: name, Index: index))
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            int[] members = group.Select(item => item.Index).ToArray();
            if (members.Length == 1)
            {
                usable.Add(members[0]);
                continue;
            }

            int[] activeMembers = members.Where(active.Contains).ToArray();
            usable.AddRange(activeMembers.Length > 0 ? activeMembers : members);
        }

        usable.Sort();
        return usable;
    }
}
