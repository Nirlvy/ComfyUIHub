namespace Hub;

// The release table describes declarations. Only the workspace's own live registry
// can establish that a node or a particular value is actually offered in this run.
internal sealed record WorkflowCoreReview(CoreSupport State, string Title, string Reason)
{
    internal static WorkflowCoreReview? Inspect(SourcePin? pin, WorkflowNode node, WorkflowOption? option,
        NodeRegistry? live)
    {
        if (option is { Value: null }) return null;
        var rule = WorkflowCoreCompatibility.Check(pin, node.Type, option);
        var schema = live?.Find(node.Type);
        if (schema?.Module?.StartsWith("custom_nodes.", StringComparison.Ordinal) == true) return null;
        if (live != null && schema == null)
        {
            // A missing node explains all its options. Don't offer a second remedy for each field.
            if (option != null) return null;
            string next = rule?.State == CoreSupport.Missing
                ? $"可核对 {rule.VerifiedVersion} 的本体声明。" : "请核对本体版本和启动日志。";
            return new(CoreSupport.Missing, node.Type, "当前服务未注册该节点。" + next);
        }
        if (rule == null) return null;
        string title = option == null ? node.Type : $"{node.Type}.{option.Field} = {option.Value}";
        bool? registered = option == null ? schema != null ? true : null :
            schema?.Options.GetValueOrDefault(option.Field)?.Contains(option.Value!);
        if (registered == true)
            return new(CoreSupport.Available, title, rule.State == CoreSupport.Missing
                ? $"当前服务已列出，与 {rule.Version} 本体声明不同。" : "当前服务已列出。");
        if (registered == false)
            return new(CoreSupport.Missing, title, rule.State == CoreSupport.Available
                ? $"当前服务未列出，{rule.Version} 已声明。请核对启动日志和节点来源。"
                : $"当前服务未列出。已核对 {rule.VerifiedVersion} 的本体声明。");
        string source = live == null ? "" : "服务未返回选项列表。";
        return rule.State switch
        {
            CoreSupport.Available => new(rule.State, title, source + $"{rule.Version} 已声明，待核对注册。"),
            CoreSupport.Missing => new(rule.State, title,
                source + $"{rule.Version} 未提供，{rule.VerifiedVersion} 已提供。"),
            _ => new(rule.State, title, source + $"当前构建没有匹配的版本记录。{rule.VerifiedVersion} 已提供。")
        };
    }
}
