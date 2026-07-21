namespace Lcsc2Ad.Core.Versioning;

public enum ImportConflictPolicy
{
    Skip,
    Overwrite,
    CreateNewVersion,
    MetadataOnly,
    CompareThenDecide
}

public enum ConflictDisposition
{
    Skip,
    Proceed,
    RequiresUserDecision,
    Blocked
}

public sealed record ConflictPolicyResult(ConflictDisposition Disposition, string Code, string Message)
{
    public bool CanProceed => Disposition == ConflictDisposition.Proceed;
}

public static class ImportConflictPolicyEvaluator
{
    public static ConflictPolicyResult Evaluate(
        ImportConflictPolicy policy,
        ComponentDiffResult difference,
        bool breakingChangeExplicitlyApproved = false)
    {
        ArgumentNullException.ThrowIfNull(difference);
        if (difference.IsIdentical)
        {
            return new(ConflictDisposition.Skip, "IMPORT_IDENTICAL", "模型内容完全相同，不创建重复版本。");
        }

        return policy switch
        {
            ImportConflictPolicy.Skip => new(ConflictDisposition.Skip, "IMPORT_SKIPPED", "检测到已有器件，按跳过策略不写入。"),
            ImportConflictPolicy.CreateNewVersion => new(ConflictDisposition.Proceed, "IMPORT_NEW_VERSION", "创建独立内容哈希版本，不覆盖已有库。"),
            ImportConflictPolicy.CompareThenDecide => new(ConflictDisposition.RequiresUserDecision, "IMPORT_DIFF_REVIEW_REQUIRED", "已生成差异，等待用户选择处理策略。"),
            ImportConflictPolicy.MetadataOnly when difference.Changes.Any(change => change.Kind >= ComponentChangeKind.GraphicsChanged) =>
                new(ConflictDisposition.Blocked, "E_IMPORT_METADATA_ONLY_GRAPHICS", "差异包含符号、引脚或封装变化，不能使用仅更新元数据策略。"),
            ImportConflictPolicy.MetadataOnly => new(ConflictDisposition.Proceed, "IMPORT_METADATA_ONLY", "仅更新元数据和供应快照。"),
            ImportConflictPolicy.Overwrite when difference.HasBreakingChange && !breakingChangeExplicitlyApproved =>
                new(ConflictDisposition.Blocked, "E_IMPORT_BREAKING_CHANGE", "引脚映射或编号集合发生破坏性变化，禁止静默覆盖。"),
            ImportConflictPolicy.Overwrite => new(ConflictDisposition.Proceed, "IMPORT_OVERWRITE", "覆盖已有器件版本。"),
            _ => throw new ArgumentOutOfRangeException(nameof(policy))
        };
    }
}
