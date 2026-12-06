using Jellyfin.Plugin.YouTube.Access;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class PlaySessionTests
{
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid(), Video = Guid.NewGuid(), Other = Guid.NewGuid();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_session_given_to_a_user_for_an_item_is_theirs()
    {
        var sessions = new PlaySessions(new Clock());
        sessions.Grant("abc", Video, Alice);
        Assert.Equal(Alice, sessions.UserOf("abc", Video));
    }

    [Fact]
    public void Another_item_another_session_or_no_session_is_nobodys()
    {
        var sessions = new PlaySessions(new Clock());
        sessions.Grant("abc", Video, Alice);
        Assert.Null(sessions.UserOf("abc", Other));
        Assert.Null(sessions.UserOf("def", Video));
        Assert.Null(sessions.UserOf(null, Video));
        Assert.Null(sessions.UserOf("", Video));
    }

    [Fact]
    public void Nothing_is_noted_without_a_session_an_item_or_a_user()
    {
        var sessions = new PlaySessions(new Clock());
        sessions.Grant(null, Video, Alice);
        sessions.Grant("", Video, Alice);
        sessions.Grant("abc", Guid.Empty, Alice);
        sessions.Grant("abc", Video, Guid.Empty);
        Assert.Null(sessions.UserOf("abc", Video));
        Assert.Null(sessions.UserOf("abc", Guid.Empty));
    }

    [Fact]
    public void Two_users_with_different_sessions_stay_apart()
    {
        var sessions = new PlaySessions(new Clock());
        sessions.Grant("a", Video, Alice);
        sessions.Grant("b", Video, Bob);
        Assert.Equal(Alice, sessions.UserOf("a", Video));
        Assert.Equal(Bob, sessions.UserOf("b", Video));
    }

    [Fact]
    public void A_session_lapses_unless_it_is_used()
    {
        var clock = new Clock();
        var sessions = new PlaySessions(clock);
        sessions.Grant("abc", Video, Alice);

        // each use keeps it for another while: a long film asks for the file again and again
        for (var hour = 0; hour < 5; hour++)
        {
            clock.Now += TimeSpan.FromHours(11);
            Assert.Equal(Alice, sessions.UserOf("abc", Video));
        }

        clock.Now += PlaySessions.Kept;
        Assert.Null(sessions.UserOf("abc", Video));
        Assert.Null(sessions.UserOf("abc", Video));
    }

    [Fact]
    public void Lapsed_sessions_are_forgotten_as_new_ones_come()
    {
        var clock = new Clock();
        var sessions = new PlaySessions(clock);
        sessions.Grant("old", Video, Alice);
        clock.Now += PlaySessions.Kept + TimeSpan.FromMinutes(11);
        sessions.Grant("new", Video, Bob);
        Assert.Null(sessions.UserOf("old", Video));
        Assert.Equal(Bob, sessions.UserOf("new", Video));
    }

    [Fact]
    public void A_session_asked_again_is_given_to_the_latest_user()
    {
        var sessions = new PlaySessions(new Clock());
        sessions.Grant("abc", Video, Alice);
        sessions.Grant("abc", Video, Bob);
        Assert.Equal(Bob, sessions.UserOf("abc", Video));
    }
}
