using Jellyfin.Plugin.YouTube.Access;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class ChannelAccessTests
{
    private static readonly Guid Channel = Guid.NewGuid(), Other = Guid.NewGuid(), Another = Guid.NewGuid();

    [Fact]
    public void A_user_let_in_without_the_channel_gets_it_beside_the_others()
    {
        var wanted = ChannelAccess.Wanted(allowed: true, allChannels: false, [Other, Another], Channel);
        Assert.Equal([Other, Another, Channel], wanted!);
    }

    [Fact]
    public void A_user_let_in_with_no_channels_gets_only_ours() => Assert.Equal([Channel], ChannelAccess.Wanted(true, false, [], Channel)!);

    [Fact]
    public void A_user_let_in_who_has_it_is_left_alone() => Assert.Null(ChannelAccess.Wanted(true, false, [Other, Channel], Channel));

    [Fact]
    public void A_user_kept_out_loses_ours_and_only_ours()
        => Assert.Equal([Other, Another], ChannelAccess.Wanted(false, false, [Other, Channel, Another], Channel)!);

    [Fact]
    public void A_user_kept_out_who_lacks_it_is_left_alone() => Assert.Null(ChannelAccess.Wanted(false, false, [Other], Channel));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_user_with_all_channels_is_never_changed(bool allowed)
    {
        Assert.Null(ChannelAccess.Wanted(allowed, true, [], Channel));
        Assert.Null(ChannelAccess.Wanted(allowed, true, [Channel], Channel));
    }

    [Fact]
    public void Nothing_is_done_without_a_channel_to_name() => Assert.Null(ChannelAccess.Wanted(true, false, [Other], Guid.Empty));

    [Fact]
    public void Managing_is_on_by_default() => Assert.True(new PluginConfiguration().ManageChannelAccess);
}
