namespace ThixSync.Core.Storage;

/// <summary>
/// The tags of a file as text (<see cref="StorageEntry.Tags"/>): lower-case words joined by ';', sorted, each once. Mail flags are
/// <c>seen</c>, <c>flagged</c>, <c>answered</c>, <c>draft</c>, <c>forwarded</c>; a Gmail label is <c>label:&lt;name&gt;</c>, any other
/// IMAP keyword <c>kw:&lt;keyword&gt;</c> (labels and keywords keep their case). Null and "" both mean "no tags".
/// </summary>
public static class ItemTags
{
    public const string Seen = "seen";
    public const string Flagged = "flagged";
    public const string Answered = "answered";
    public const string Draft = "draft";
    public const string Forwarded = "forwarded";
    public const string LabelPrefix = "label:";
    public const string KeywordPrefix = "kw:";

    /// <summary>The tags in their one written form ("" when there are none).</summary>
    public static string Normalize(string? tags) => Join(Split(tags));

    public static string Join(IEnumerable<string> tags) =>
        string.Join(';', tags.Select(tag => tag.Trim()).Where(tag => tag.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    public static SortedSet<string> Split(string? tags)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(tags))
        {
            return set;
        }

        foreach (var tag in tags.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(tag.Contains(':') ? tag : tag.ToLowerInvariant());
        }

        return set;
    }

    public static bool AreEqual(string? first, string? second) => string.Equals(Normalize(first), Normalize(second), StringComparison.Ordinal);

    public static bool Has(string? tags, string tag) => Split(tags).Contains(tag);

    /// <summary>
    /// The tags of both sides after a three-way merge with what each side had after the last run: a tag one side added or removed
    /// since then is added or removed on the other side too; when both sides changed the same tag differently, it stays (a flag is
    /// never a conflict). Without a last state (<paramref name="sourceBase"/> and <paramref name="targetBase"/> null) both sides
    /// get every tag of either side.
    /// </summary>
    public static string Merge(string? source, string? sourceBase, string? target, string? targetBase, bool hasBase)
    {
        var current = Split(source);
        var other = Split(target);
        if (!hasBase)
        {
            current.UnionWith(other);
            return Join(current);
        }

        var baseOfSource = Split(sourceBase);
        var baseOfTarget = Split(targetBase);
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var tag in current.Concat(other).Concat(baseOfSource).Concat(baseOfTarget).Distinct(StringComparer.Ordinal))
        {
            var inSource = current.Contains(tag);
            var inTarget = other.Contains(tag);
            var sourceChanged = inSource != baseOfSource.Contains(tag);
            var targetChanged = inTarget != baseOfTarget.Contains(tag);
            var keep = (sourceChanged, targetChanged) switch
            {
                (true, false) => inSource,
                (false, true) => inTarget,
                _ => inSource || inTarget,
            };

            if (keep)
            {
                result.Add(tag);
            }
        }

        return Join(result);
    }
}
