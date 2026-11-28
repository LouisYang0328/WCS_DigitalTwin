namespace WcsGateway.Data;

/// <summary>
/// 顶栏模块注册表。页面(pages)回答"这个项目/这个人有没有这项能力",
/// 导航(nav)回答"在顶栏哪个分组里、以什么名称出现"——两者解耦:
/// 新增页面只需在 <see cref="ItemCatalog"/> 登记一条,前端不再改结构。
/// 权限、功能点、运行模式的过滤仍发生在 capabilities 装配阶段,本注册表不重复判断。
/// </summary>
public static class ProjectNavigation
{
    public sealed record GroupDefinition(string Key, string Label, string Icon, int Order);

    /// <summary>页面在顶栏中的展示定义;PageKey 与 <see cref="ProjectPage.Key"/> 一致。</summary>
    public sealed record ItemDefinition(string PageKey, string Group, string Title, string Description,
        string Short, int Order);

    public sealed record NavItem(string Key, string Title, string Description, string Short, string Path,
        bool Custom, int Order);

    public sealed record NavGroup(string Key, string Label, string Icon, int Order, IReadOnlyList<NavItem> Items);

    public static readonly IReadOnlyList<GroupDefinition> Groups =
    [
        new("connections", "设备连接", "connection", 10),
        new("integrations", "集成互联", "database", 20),
        new("admin", "项目管理", "layers", 30),
        new("modeling", "建模工作台", "model", 35),
        new("custom", "定制页面", "pages", 40)
    ];

    private static readonly IReadOnlyList<ItemDefinition> ItemCatalog =
    [
        // Group 为空 = 已在"页面展示"模块承载(三维落地页),不再单独出业务模块。
        new(ProjectFeatures.Twin, "", "三维现场", "", "", 0),
        new(ProjectFeatures.Devices, "connections", "真实 PLC", "配置现场设备与 DB 点位", "真实 PLC", 10),
        new(ProjectFeatures.Simulator, "connections", "模拟 PLC", "本机信号输入与演示", "模拟 PLC", 20),
        new("integrations", "integrations", "连接目标", "MySQL / SQL Server / Oracle / Redis", "数据库 / 缓存", 10),
        new("admin", "admin", "项目与建模", "新建项目 · 库区楼层 · CAD 图纸", "建模 / 图纸", 10),
        new("modeling", "modeling", "CAD 导入与发布", "预检 · 校验 · 绑定 · 发布 · 回退", "导入 / 发布", 10)
    ];

    /// <summary>
    /// 按已下发的页面集合装配导航。空分组不下发;已登记但没有分组的页面(如三维落地页)
    /// 只作为页面保留、不产生入口;未登记的页面统一归入"更多",避免能力存在但入口消失。
    /// </summary>
    public static IReadOnlyList<NavGroup> Build(IEnumerable<ProjectPage> pages)
    {
        var byKey = new Dictionary<string, ProjectPage>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in pages)
            if (!page.Custom) byKey.TryAdd(page.Key, page);

        var items = new List<(string Group, NavItem Item)>();
        var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in ItemCatalog)
        {
            registered.Add(definition.PageKey);
            if (string.IsNullOrEmpty(definition.Group)) continue;
            if (!byKey.TryGetValue(definition.PageKey, out var page)) continue;
            items.Add((definition.Group, new NavItem(definition.PageKey, definition.Title,
                definition.Description, definition.Short, page.Path, false, definition.Order)));
        }

        foreach (var page in pages)
        {
            // 定制页面沿用原顶栏行为:条目副标题显示"项目定制",模块摘要不带短标签。
            if (page.Custom)
            {
                items.Add(("custom", new NavItem(page.Key, page.Label, "项目定制", "", page.Path, true, 0)));
                continue;
            }
            if (registered.Contains(page.Key)) continue;
            // 未登记:以页面自身的名称/路径兜底,不因注册表遗漏而丢入口。
            items.Add(("more", new NavItem(page.Key, page.Label, "", "", page.Path, false, 0)));
        }

        var groups = new List<NavGroup>();
        foreach (var group in Groups.OrderBy(item => item.Order))
        {
            var groupItems = Order(items, group.Key);
            if (groupItems.Length == 0) continue;
            groups.Add(new NavGroup(group.Key, group.Label, group.Icon, group.Order, groupItems));
        }

        var knownGroups = Groups.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var leftovers = items
            .Select(entry => entry.Group)
            .Where(key => !knownGroups.Contains(key))
            .Distinct(StringComparer.Ordinal)
            .SelectMany(key => Order(items, key))
            .ToArray();
        if (leftovers.Length > 0)
            groups.Add(new NavGroup("more", "更多", "pages", 90, leftovers));
        return groups;

        static NavItem[] Order(List<(string Group, NavItem Item)> source, string groupKey) => source
            .Where(entry => string.Equals(entry.Group, groupKey, StringComparison.Ordinal))
            .Select(entry => entry.Item)
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Title, StringComparer.Ordinal)
            .ToArray();
    }
}
