using System.Globalization;
using System.Text.Json;

namespace VkBrowserClient;

/// <summary>A root comment and the visible responses. Missing replies are never evidence of an unanswered request.</summary>
public sealed record VkComment(long Id, long AuthorId, string Text, bool AnsweredByOwner, bool Incomplete);
public sealed record VkComments(IReadOnlyList<VkComment> Items, bool Partial);

public sealed partial class VkClipsService
{
    public Task<VkComments> GetCommentsAsync(long ownerId, long videoId, CancellationToken cancellationToken = default)
        => CommentApi.ReadAsync(_client, false, ownerId, videoId, cancellationToken);

    public Task<long> ReplyToCommentAsync(long ownerId, long videoId, long commentId, string text,
        CancellationToken cancellationToken = default)
        => CommentApi.ReplyAsync(_client, false, ownerId, videoId, commentId, text, cancellationToken);
}

public sealed partial class VkWallService
{
    public Task<VkComments> GetCommentsAsync(long ownerId, long postId, CancellationToken cancellationToken = default)
        => CommentApi.ReadAsync(_client, true, ownerId, postId, cancellationToken);

    public Task<long> ReplyToCommentAsync(long ownerId, long postId, long commentId, string text,
        CancellationToken cancellationToken = default)
        => CommentApi.ReplyAsync(_client, true, ownerId, postId, commentId, text, cancellationToken);

    /// <summary>Find recent posts made by this owner with the exact clip attached, excluding other authors and reposts.</summary>
    public async Task<IReadOnlyList<long>> FindRecentClipPostsAsync(long ownerId, long videoId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ownerId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(videoId);
        var api = await _client.RequireApiAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await api.CallAsync("wall.get", new Dictionary<string, string>
        {
            ["owner_id"] = ownerId.ToString(CultureInfo.InvariantCulture), ["filter"] = "owner", ["count"] = "50"
        }, cancellationToken).ConfigureAwait(false);
        var result = VkWebApi.GetResponseOrThrow(doc, "wall.get");
        var ids = new HashSet<long>();
        foreach (var post in result.GetProperty("items").EnumerateArray())
        {
            if (CommentApi.Id(post, "owner_id") != ownerId || CommentApi.Id(post, "from_id") != ownerId ||
                post.TryGetProperty("copy_history", out _) || !post.TryGetProperty("attachments", out var attachments))
                continue;
            foreach (var item in attachments.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var type) || type.GetString() is not ("video" or "clip") ||
                    !item.TryGetProperty(type.GetString()!, out var clip) ||
                    CommentApi.Id(clip, "owner_id") != ownerId || CommentApi.Id(clip, "id") != videoId) continue;
                if (CommentApi.Id(post, "id") is > 0 and var id) ids.Add(id);
            }
        }
        await _client.PersistSessionAsync(cancellationToken).ConfigureAwait(false);
        return ids.Order().ToArray();
    }
}

internal static class CommentApi
{
    internal static long Id(JsonElement element, string key) =>
        element.TryGetProperty(key, out var n) && n.TryGetInt64(out var value) ? value : 0;

    private static Dictionary<string, string> Scope(bool wall, long ownerId, long objectId)
    {
        if (ownerId == 0) throw new ArgumentOutOfRangeException(nameof(ownerId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(objectId);
        return new()
        {
            ["owner_id"] = ownerId.ToString(CultureInfo.InvariantCulture),
            [wall ? "post_id" : "video_id"] = objectId.ToString(CultureInfo.InvariantCulture)
        };
    }

    internal static async Task<VkComments> ReadAsync(VkClient client, bool wall, long ownerId, long objectId, CancellationToken ct)
    {
        var args = Scope(wall, ownerId, objectId);
        var method = wall ? "wall.getComments" : "video.getComments";
        args["count"] = "100";
        args["sort"] = "desc";
        if (wall) args["thread_items_count"] = "10";
        var api = await client.RequireApiAsync(ct).ConfigureAwait(false);
        var roots = new Dictionary<long, VkComment>();
        var answered = new HashSet<long>();
        var seen = new HashSet<long>();
        var partial = false;
        int? total = null;
        var offset = 0;
        for (var page = 0; page < 10; page++)
        {
            args["offset"] = offset.ToString(CultureInfo.InvariantCulture);
            using var doc = await api.CallAsync(method, args, ct).ConfigureAwait(false);
            var data = VkWebApi.GetResponseOrThrow(doc, method);
            var items = data.GetProperty("items");
            var count = data.GetProperty("count").GetInt32();
            total ??= count;
            partial |= count != total || count < 0;
            foreach (var item in items.EnumerateArray())
            {
                var id = Id(item, "id");
                var author = Id(item, "from_id");
                if (id <= 0 || !seen.Add(id)) { partial = true; continue; }
                if (item.TryGetProperty("deleted", out var deleted) && deleted.ToString() is "1" or "True") continue;
                if (author == 0) { partial = true; continue; }
                var parent = Id(item, "reply_to_comment");
                if (parent > 0)
                {
                    if (author == ownerId) answered.Add(parent);
                    continue;
                }
                if (Id(item, "reply_to_user") != 0 || author == ownerId || author < 0) continue;
                var incomplete = false;
                if (item.TryGetProperty("thread", out var thread) && thread.ValueKind == JsonValueKind.Object)
                {
                    var loaded = 0;
                    if (thread.TryGetProperty("items", out var replies))
                        foreach (var reply in replies.EnumerateArray())
                        {
                            loaded++;
                            if (Id(reply, "from_id") == ownerId) answered.Add(id);
                        }
                    incomplete = !thread.TryGetProperty("count", out var n) || n.GetInt32() != loaded;
                }
                roots[id] = new(id, author, item.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "", false, incomplete);
            }
            offset += items.GetArrayLength();
            if (offset >= count || items.GetArrayLength() == 0) break;
        }
        await client.PersistSessionAsync(ct).ConfigureAwait(false);
        return new(roots.Values.Select(r => r with { AnsweredByOwner = answered.Contains(r.Id) }).ToArray(),
            partial || offset != total);
    }

    internal static async Task<long> ReplyAsync(VkClient client, bool wall, long ownerId, long objectId,
        long commentId, string text, CancellationToken ct)
    {
        var args = Scope(wall, ownerId, objectId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var method = wall ? "wall.createComment" : "video.createComment";
        args["reply_to_comment"] = commentId.ToString(CultureInfo.InvariantCulture);
        args["message"] = text;
        var api = await client.RequireApiAsync(ct).ConfigureAwait(false);
        using var doc = await api.CallAsync(method, args, ct).ConfigureAwait(false);
        var response = VkWebApi.GetResponseOrThrow(doc, method);
        var id = response.ValueKind == JsonValueKind.Number ? response.GetInt64() : Id(response, "comment_id");
        if (id <= 0) throw new VkClientException("VK did not confirm the reply id.");
        await client.PersistSessionAsync(ct).ConfigureAwait(false);
        return id;
    }
}
