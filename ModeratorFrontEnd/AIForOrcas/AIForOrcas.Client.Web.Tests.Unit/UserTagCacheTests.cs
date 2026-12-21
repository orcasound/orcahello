using AIForOrcas.Client.Web.Services;

namespace AIForOrcas.Client.Web.Tests.Unit;

[TestClass]
public class UserTagCacheTests
{
    [TestMethod]
    public void Tags_AreIsolatedByUserAndCopiedOnReadAndWrite()
    {
        var cache = new UserTagCache();
        var tags = new List<string> { "orca" };
        cache.SetTags("moderator-1", tags);
        cache.SetTags("moderator-2", new List<string> { "vessel" });
        tags.Add("bird");
        var returned = cache.GetTags("moderator-1");
        returned.Clear();

        CollectionAssert.AreEqual(new[] { "orca" }, cache.GetTags("moderator-1"));
        CollectionAssert.AreEqual(new[] { "vessel" }, cache.GetTags("moderator-2"));
        Assert.AreEqual(0, cache.GetTags("unknown").Count);
    }

    [TestMethod]
    public void SetTags_InvalidInputs_DoNotReplaceExistingTags()
    {
        var cache = new UserTagCache();
        cache.SetTags("moderator", new List<string> { "orca" });
        cache.SetTags("moderator", null);
        cache.SetTags(null, new List<string> { "bird" });
        cache.SetTags(" ", new List<string> { "bird" });

        CollectionAssert.AreEqual(new[] { "orca" }, cache.GetTags("moderator"));
        Assert.AreEqual(0, cache.GetTags(null).Count);
        Assert.AreEqual(0, cache.GetTags(" ").Count);
    }
}
