namespace IHLDota2Bot.Tests;

/// <summary>
/// The Dota lobby password must not be derivable from the public lobby name, but the
/// launch path and /me/match must always agree on it.
/// </summary>
public class LobbyCredentialsTests
{
    private static readonly byte[] Secret = "a-test-secret-of-reasonable-size"u8.ToArray();
    private const string LobbyId = "abcdef12-3456-7890-abcd-ef1234567890";

    [Fact]
    public void Password_DiffersFromTheName()
    {
        var credentials = new LobbyCredentials(Secret);

        Assert.NotEqual(credentials.NameFor(LobbyId), credentials.PasswordFor(LobbyId));
        Assert.DoesNotContain("abcdef12", credentials.PasswordFor(LobbyId));
    }

    [Fact]
    public void Password_IsDeterministicForTheSameSecret() =>
        Assert.Equal(
            new LobbyCredentials(Secret).PasswordFor(LobbyId),
            new LobbyCredentials(Secret).PasswordFor(LobbyId)
        );

    [Fact]
    public void Password_DependsOnTheSecret() =>
        Assert.NotEqual(
            new LobbyCredentials(Secret).PasswordFor(LobbyId),
            new LobbyCredentials("another-secret"u8.ToArray()).PasswordFor(LobbyId)
        );

    [Fact]
    public void Password_DiffersPerLobby()
    {
        var credentials = new LobbyCredentials(Secret);

        Assert.NotEqual(credentials.PasswordFor(LobbyId), credentials.PasswordFor("other-lobby"));
    }

    [Fact]
    public void Password_IsShortEnoughToType()
    {
        var password = new LobbyCredentials(Secret).PasswordFor(LobbyId);

        Assert.Equal(10, password.Length);
        Assert.Matches("^[0-9a-f]+$", password);
    }

    [Fact]
    public void Name_IsThePublicLobbyName() =>
        Assert.Equal("Dota2IHL-abcdef12", new LobbyCredentials(Secret).NameFor(LobbyId));

    [Fact]
    public void EmptySecret_IsRejected() =>
        Assert.Throws<ArgumentException>(() => new LobbyCredentials([]));
}
