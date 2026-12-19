namespace VkBrowserClient.Tests;

public sealed partial class PublicationApiTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Comments_are_bound_to_object_and_parent_and_observe_both_reply_formats(bool wall)
    {
        var calls = new List<ApiCall>();
        var api = new RecordingHandler(async (request, ct) =>
        {
            var call = await ApiCall.FromAsync(request, ct);
            calls.Add(call);
            if (calls.Count == 1) return Json("""
                {"response":{"count":5,"items":[
                 {"id":9,"from_id":42,"reply_to_comment":8,"text":"done"},
                 {"id":8,"from_id":7,"text":"gift"},
                 {"id":7,"from_id":6,"thread":{"count":1,"items":[{"from_id":42}]}},
                 {"id":6,"from_id":5,"thread":{"count":1}},
                 {"id":5,"from_id":4,"text":"new"}]}}
                """);
            return Json(wall ? """{"response":{"comment_id":10}}""" : """{"response":10}""");
        });
        await using var c = Client(api, api);
        var result = wall ? await c.Wall.GetCommentsAsync(42, 100) : await c.Clips.GetCommentsAsync(42, 100);
        Assert.False(result.Partial);
        Assert.Equal([8L,7L], result.Items.Where(x => x.AnsweredByOwner).Select(x => x.Id));
        Assert.Equal(6, result.Items.Single(x => x.Incomplete).Id);
        Assert.Equal(10, wall ? await c.Wall.ReplyToCommentAsync(42,100,5,"hello") :
            await c.Clips.ReplyToCommentAsync(42,100,5,"hello"));
        var prefix = wall ? "wall" : "video";
        Assert.Equal([prefix+".getComments",prefix+".createComment"],calls.Select(x=>x.Method));
        Assert.All(calls, x => { Assert.Equal("42",x.Form["owner_id"]); Assert.Equal("100",x.Form[wall?"post_id":"video_id"]); });
        Assert.Equal("5",calls.Last().Form["reply_to_comment"]);
        Assert.Equal("hello",calls.Last().Form["message"]);
        Assert.DoesNotContain("from_group",calls.Last().Form.Keys);
    }

    [Fact]
    public async Task Wall_binds_only_the_exact_clip_and_owner()
    {
        var api = new RecordingHandler((_,_) => Task.FromResult(Json("""
            {"response":{"items":[
            {"owner_id":42,"from_id":42,"id":1,"attachments":[{"type":"video","video":{"owner_id":42,"id":8}}]},
            {"owner_id":42,"from_id":42,"id":2,"attachments":[{"type":"video","video":{"owner_id":41,"id":8}}]},
            {"owner_id":42,"from_id":41,"id":3,"attachments":[{"type":"video","video":{"owner_id":42,"id":8}}]},
            {"owner_id":42,"from_id":42,"id":4,"attachments":[{"type":"clip","clip":{"owner_id":42,"id":9}}]}]}}
            """)));
        await using var c = Client(api,api);
        Assert.Equal([1L], await c.Wall.FindRecentClipPostsAsync(42,8));
    }

    [Fact]
    public async Task Missing_page_is_partial_and_invalid_reply_is_never_retried()
    {
        int calls = 0;
        var api = new RecordingHandler((_,_) => Task.FromResult(Json(++calls == 1 ?
            """{"response":{"count":2,"items":[]}}""" : """{"response":0}""")));
        await using var c = Client(api,api);
        Assert.True((await c.Clips.GetCommentsAsync(42,8)).Partial);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => c.Clips.ReplyToCommentAsync(42,8,0,"text"));
        await Assert.ThrowsAsync<VkClientException>(() => c.Clips.ReplyToCommentAsync(42,8,1,"text"));
        Assert.Equal(2, calls);
    }
}
