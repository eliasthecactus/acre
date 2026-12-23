using Acre.Web;
using Xunit;

namespace Acre.Tests;

public sealed class PagerTests
{
    private static readonly Dictionary<string, string?> Filters = new() { ["q"] = "fin", ["unowned"] = "False", ["size"] = "999" };

    [Theory]
    [InlineData(25, 25)]
    [InlineData(500, 500)]
    [InlineData(0, Pager.DefaultSize)]
    [InlineData(-1, Pager.DefaultSize)]
    [InlineData(10000, Pager.DefaultSize)]
    [InlineData(51, Pager.DefaultSize)]
    public void Only_supported_sizes_are_used(int requested, int expected) => Assert.Equal(expected, Pager.Normalize(requested));

    [Fact]
    public void Links_keep_filters_and_a_chosen_size()
    {
        var pager = new Pager(2, true, "/Admin/Groups", Filters, 250);
        Assert.Equal("/Admin/Groups?q=fin&p=3&size=250", pager.Link(3));
        Assert.Equal("/Admin/Groups?q=fin&p=1&size=100", pager.SizeLink(100));
    }

    [Fact]
    public void A_second_list_keeps_the_page_of_the_first()
    {
        var pager = new Pager(1, true, "/Review", new Dictionary<string, string?> { ["p"] = "3" }, Key: "done");
        Assert.Equal("/Review?p=3&done=2", pager.Link(2));
    }

    [Fact]
    public void The_default_size_stays_out_of_links()
    {
        var pager = new Pager(1, true, "/Admin/Groups", Filters);
        Assert.Equal("/Admin/Groups?q=fin&p=2", pager.Link(2));
        Assert.Equal("/Admin/Groups?q=fin&p=1", pager.SizeLink(Pager.DefaultSize));
    }

    [Fact]
    public void The_footer_shows_while_paging_or_with_another_size()
    {
        Assert.False(new Pager(1, false, "/", Filters).Visible);
        Assert.True(new Pager(1, true, "/", Filters).Visible);
        Assert.True(new Pager(1, false, "/", Filters, 100).Visible);
    }
}
