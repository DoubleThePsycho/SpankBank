using SpankBank.Data.Downloads;

namespace SpankBank.Tests;

public class LivePostInfoTests
{
    private const string Md5 = "7ed3191cc8973e6f770aed2d46f8b21b";

    [Fact]
    public void The_current_file_of_a_replaced_post_is_read_from_the_files_object()
    {
        var info = LivePostInfo.Parse("""
            {"post":{"id":1,"files":{"meta":{"md5":"MD5","ext":"jpg","size":1455321},"original":{"width":1875,"height":1598,"url":"x"}},
             "flags":{"deleted":false}}}
            """.Replace("MD5", Md5))!;

        Assert.False(info.Deleted);
        Assert.Equal(Md5, info.Md5);
        Assert.Equal("jpg", info.Ext);
        Assert.Equal((1875, 1598, 1455321L), (info.Width, info.Height, info.FileSize));
    }

    [Fact]
    public void Sites_that_still_write_a_file_object_are_understood_and_deletion_is_read()
    {
        var info = LivePostInfo.Parse("""
            {"post":{"file":{"width":10,"height":20,"ext":"png","size":5,"md5":"MD5"},"flags":{"deleted":true}}}
            """.Replace("MD5", Md5))!;

        Assert.True(info.Deleted);
        Assert.Equal(Md5, info.Md5);
        Assert.Equal((10, 20), (info.Width, info.Height));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>Please wait</html>")]
    [InlineData("""{"success":false,"reason":"not found"}""")]
    public void An_answer_that_is_not_a_post_is_not_trusted(string answer)
        => Assert.Null(LivePostInfo.Parse(answer));
}
