using System.Net;
using System.Text.RegularExpressions;
using UWatchTube.Domain;

namespace UWatchTube.Api.Controllers;

/// <summary>A comment with its (possibly nested) children and stub state.</summary>
internal sealed record CommentNode(VideoComment Row, bool Stub, List<CommentNode> Children);

/// <summary>
/// Single Reddit-style tree builder shared by the player and forum endpoints.
/// Rules: blocked leaf comments are dropped; a blocked comment that still has
/// visible descendants is kept as a redacted stub so the conversation keeps
/// its context. Replies that @-mention an earlier author in the same thread
/// nest under that reply (depth-capped); everything else stays chronological.
/// </summary>
internal static class CommentTreeBuilder
{
    public static string Decode(string? text) => WebUtility.HtmlDecode(text ?? string.Empty);

    private static readonly Regex MentionRegex = new(@"^\s*@([A-Za-z0-9][A-Za-z0-9._-]{0,63})", RegexOptions.Compiled);

    public static string? MentionTarget(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = MentionRegex.Match(text);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static DateTimeOffset When(VideoComment r) => r.PublishedAtUtc ?? r.FetchedAtUtc;

    /// <param name="topRows">Caller-ordered top-level comments (parent id null).</param>
    /// <param name="allRows">All rows for lookup (threads + replies).</param>
    /// <param name="isHidden">Blocked-author predicate.</param>
    /// <param name="nestReplies">False keeps the legacy flat one-level shape.</param>
    /// <returns>Roots plus the number of fully-removed (hidden, childless) rows.</returns>
    public static (List<CommentNode> Roots, int HiddenCount) Build(
        IReadOnlyList<VideoComment> topRows,
        IReadOnlyList<VideoComment> allRows,
        Func<VideoComment, bool> isHidden,
        bool nestReplies,
        int maxDepth = 6)
    {
        var byParent = allRows
            .Where(r => !string.IsNullOrWhiteSpace(r.ParentYouTubeCommentId))
            .GroupBy(r => r.ParentYouTubeCommentId!)
            .ToDictionary(g => g.Key, g => g.OrderBy(When).ThenByDescending(r => r.LikeCount).ToList(), StringComparer.Ordinal);
        int hidden = 0;
        var roots = new List<CommentNode>();
        foreach (var top in topRows)
        {
            var node = BuildNode(top, 0);
            if (node is not null) roots.Add(node);
            else hidden++;
        }
        return (roots, hidden);

        CommentNode? BuildNode(VideoComment row, int depth)
        {
            var direct = byParent.TryGetValue(row.YouTubeCommentId, out var kids) ? kids : new List<VideoComment>();
            var children = new List<CommentNode>();
            if (nestReplies && depth + 1 < maxDepth)
            {
                var latestByAuthor = new Dictionary<string, CommentNode>(StringComparer.OrdinalIgnoreCase);
                foreach (var child in direct)
                {
                    var target = MentionTarget(child.Text);
                    var self = CommentAuthorBlockMatcher.Normalize(child.Author);
                    if (target is not null && target != self && latestByAuthor.TryGetValue(target, out var parent))
                    {
                        var nested = BuildNode(child, depth + 1);
                        if (nested is not null)
                        {
                            parent.Children.Add(nested);
                            latestByAuthor[CommentAuthorBlockMatcher.Normalize(child.Author)] = nested;
                        }
                        else hidden++;
                        continue;
                    }
                    var node = BuildNode(child, depth + 1);
                    if (node is not null)
                    {
                        children.Add(node);
                        latestByAuthor[CommentAuthorBlockMatcher.Normalize(child.Author)] = node;
                    }
                    else hidden++;
                }
            }
            else
            {
                foreach (var child in direct)
                {
                    var node = BuildNode(child, depth + 1);
                    if (node is not null) children.Add(node);
                    else hidden++;
                }
            }
            bool hiddenRow = false;
            try { hiddenRow = isHidden(row); } catch { }
            if (hiddenRow)
            {
                if (children.Count == 0) return null;
                return new CommentNode(row, true, children);
            }
            return new CommentNode(row, false, children);
        }
    }
}
