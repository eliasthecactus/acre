using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.SingleSignOn;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Acre.Tests;

public sealed class LdapSignInTests
{
    private const string Reader = "CN=reader,DC=example,DC=test", Kim = "CN=Kim (A*),OU=Staff,DC=example,DC=test";
    private static readonly SecretBox Secrets = new(new EphemeralDataProtectionProvider());
    private static readonly Guid KimId = new("10000000-0000-4000-8000-00000000002a");

    private static byte[] Sid(byte rid) => [1, 2, 0, 0, 0, 0, 0, 5, 21, 0, 0, 0, rid, 0, 0, 0];
    private static Guid GroupId(int number) => new($"20000000-0000-4000-8000-{number:d12}");

    private static SignInProvider Provider(FakeDirectory directory, SignInKind kind) => new()
    {
        Kind = kind, Authority = directory.Address, ClientId = Reader, Secret = Secrets.Protect("reader-password"), UserBase = "DC=example,DC=test"
    };

    private static FakeDirectory.Entry AdGroup(int number, string name, params string[] members) => new($"CN={name},OU=Groups,DC=example,DC=test",
        [("objectClass", "group"), ("cn", name), ("objectGUID", GroupId(number).ToByteArray()), ("objectSid", Sid((byte)number)), .. members.Select(m => ("member", (object)m))]);

    private static FakeDirectory Ad(bool startTls = false)
    {
        var directory = new FakeDirectory(startTls);
        directory.Entries.Add(new(Reader) { Password = "reader-password" });
        directory.Entries.Add(new(Kim, ("objectCategory", "person"), ("objectClass", "user"), ("sAMAccountName", "kim"), ("userPrincipalName", "kim@example.test"), ("mail", "kim.b@example.test"),
            ("objectGUID", KimId.ToByteArray()), ("objectSid", Sid(99)), ("primaryGroupID", "3"), ("userAccountControl", "512"), ("accountExpires", "9223372036854775807"), ("displayName", "Kim B"), ("cn", "Kim (A*)"))
        { Password = "right" });
        directory.Entries.AddRange([AdGroup(1, "Outer", "CN=Inner,OU=Groups,DC=example,DC=test"), AdGroup(2, "Inner", Kim), AdGroup(3, "Domain Users"),
            AdGroup(4, "Everyone here", "CN=Domain Users,OU=Groups,DC=example,DC=test"), AdGroup(5, "Other", Reader)]);
        return directory;
    }

    private static FakeDirectory Ldap()
    {
        const string kim = "uid=kim,ou=people,DC=example,DC=test";
        FakeDirectory.Entry Group(int number, string type, string member, string value) => new($"cn=g{number},ou=groups,DC=example,DC=test",
            ("objectClass", type), ("cn", $"g{number}"), ("entryUUID", GroupId(number).ToString()), (member, value));
        var directory = new FakeDirectory();
        directory.Entries.Add(new(Reader) { Password = "reader-password" });
        directory.Entries.Add(new(kim, ("objectClass", "person"), ("uid", "kim"), ("mail", "kim@example.test"), ("cn", "Kim B"), ("entryUUID", KimId.ToString())) { Password = "right" });
        directory.Entries.AddRange([Group(1, "groupOfNames", "member", "cn=g2,ou=groups,DC=example,DC=test"), Group(2, "groupOfUniqueNames", "uniqueMember", "cn=g3,ou=groups,DC=example,DC=test"),
            Group(3, "groupOfNames", "member", kim), Group(4, "posixGroup", "memberUid", "kim"), Group(5, "groupOfNames", "member", Reader)]);
        // A circle must not go on for ever.
        directory.Entries[4].Values["member"].Add("cn=g1,ou=groups,DC=example,DC=test"u8.ToArray());
        return directory;
    }

    private static string[] Ids(params int[] numbers) => numbers.Select(n => GroupId(n).ToString("D")).ToArray();
    private static async Task FailsAsync(string key, Func<Task> act)
    {
        Assert.True(Msg.TryDecode((await Assert.ThrowsAsync<DirectoryFailure>(act)).Message, out var message));
        Assert.Equal(key, message!.Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_Directory_counts_nested_and_primary_groups(bool startTls)
    {
        using var directory = Ad(startTls);
        var (provider, ldap) = (Provider(directory, SignInKind.ActiveDirectory), new LdapSignIn(Secrets, directory.Trust));
        await ldap.TestAsync(provider, default);
        foreach (var name in new[] { "KIM", "kim@example.test", "kim.b@example.test", @"EXAMPLE\kim" })
            Assert.Equal(new LdapPerson(KimId.ToString("D"), Kim, "Kim B", "kim.b@example.test", true), await ldap.FindAsync(provider, name, default));
        var access = await ldap.CheckAsync(provider, KimId.ToString("D"), [.. Ids(1, 2, 3, 4, 5), "no-id"], default);
        Assert.True(access.Active);
        Assert.Equal(Ids(1, 2, 3, 4), access.Groups);
        Assert.Equal(["Inner", "Outer"], (await ldap.FindGroupsAsync(provider, "nne", default)).Concat(await ldap.FindGroupsAsync(provider, "OUT", default)).Select(g => g.Name));
        Assert.Equal("Outer", (await ldap.GroupAsync(provider, Ids(1)[0], default))!.Name);
        Assert.Null(await ldap.GroupAsync(provider, "Outer", default));
        Assert.Equal(0, directory.PlainRequests);
    }

    [Fact]
    public async Task Other_servers_are_walked_group_by_group()
    {
        using var directory = Ldap();
        var (provider, ldap) = (Provider(directory, SignInKind.Ldap), new LdapSignIn(Secrets, directory.Trust));
        await ldap.TestAsync(provider, default);
        Assert.Equal(KimId.ToString("D"), (await ldap.FindAsync(provider, "kim@example.test", default))!.Subject);
        Assert.Equal(Ids(1, 2, 3, 4), (await ldap.CheckAsync(provider, KimId.ToString("D"), Ids(1, 2, 3, 4, 5), default)).Groups);
        provider.UserBase = "ou=groups,DC=example,DC=test";
        Assert.False((await ldap.CheckAsync(provider, KimId.ToString("D"), Ids(1), default)).Active);
    }

    [Fact]
    public async Task Only_the_right_password_is_accepted()
    {
        using var directory = Ad();
        var (provider, ldap) = (Provider(directory, SignInKind.ActiveDirectory), new LdapSignIn(Secrets, directory.Trust));
        Assert.True(await ldap.AcceptsAsync(provider, Kim, "right", default));
        Assert.False(await ldap.AcceptsAsync(provider, Kim, "wrong", default));
        var before = directory.Binds.Count;
        // The server would accept this one, as an anonymous visitor.
        Assert.False(await ldap.AcceptsAsync(provider, Kim, "", default));
        Assert.Equal(before, directory.Binds.Count);
        directory.Down = true;
        await Assert.ThrowsAsync<DirectoryFailure>(() => ldap.AcceptsAsync(provider, Kim, "right", default));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("kim)(objectClass=*")]
    [InlineData(@"\6bim")]
    [InlineData("k*")]
    [InlineData(@"EXAMPLE\")]
    public async Task A_name_cannot_change_the_question(string name)
    {
        using var directory = Ad();
        Assert.Null(await new LdapSignIn(Secrets, directory.Trust).FindAsync(Provider(directory, SignInKind.ActiveDirectory), name, default));
    }

    [Fact]
    public async Task A_user_name_wins_over_the_address_of_someone_else()
    {
        using var directory = Ad();
        var (provider, ldap) = (Provider(directory, SignInKind.ActiveDirectory), new LdapSignIn(Secrets, directory.Trust));
        FakeDirectory.Entry Person(string name, string mail) => new($"CN={name},DC=example,DC=test", ("objectCategory", "person"), ("objectClass", "user"), ("sAMAccountName", name),
            ("mail", mail), ("objectGUID", Guid.NewGuid().ToByteArray()), ("userAccountControl", "512"));
        directory.Entries.Add(Person("eve", "kim@example.test"));
        Assert.Equal(Kim, (await ldap.FindAsync(provider, "kim@example.test", default))!.Dn);
        directory.Entries.AddRange([Person("a", "same@example.test"), Person("b", "same@example.test")]);
        await FailsAsync("ldap.ambiguous", () => ldap.FindAsync(provider, "same@example.test", default));
    }

    [Fact]
    public async Task Disabled_expired_and_locked_accounts_have_no_access()
    {
        using var ad = Ad();
        var (provider, ldap) = (Provider(ad, SignInKind.ActiveDirectory), new LdapSignIn(Secrets, ad.Trust));
        async Task<bool> ActiveAsync() => (await ldap.CheckAsync(provider, KimId.ToString("D"), Ids(2), default)).Active;
        ad.Entries[1]["userAccountControl"] = "514";
        Assert.False(await ActiveAsync());
        ad.Entries[1]["userAccountControl"] = "512";
        ad.Entries[1]["accountExpires"] = $"{DateTimeOffset.UtcNow.AddMinutes(-1).ToFileTime()}";
        Assert.False(await ActiveAsync());
        ad.Entries[1]["accountExpires"] = "0";
        Assert.True(await ActiveAsync());
        ad.Hidden = ["userAccountControl"];
        await FailsAsync("ldap.status-missing", () => ActiveAsync());

        using var other = Ldap();
        (provider, ldap) = (Provider(other, SignInKind.Ldap), new LdapSignIn(Secrets, other.Trust));
        other.Entries[1]["pwdAccountLockedTime"] = "20261222120000Z";
        Assert.True(await ActiveAsync());
        other.Entries[1]["pwdAccountLockedTime"] = "000001010000Z";
        Assert.False(await ActiveAsync());
    }

    [Fact]
    public async Task The_test_names_what_is_wrong()
    {
        using var directory = Ad();
        var (provider, ldap) = (Provider(directory, SignInKind.ActiveDirectory), new LdapSignIn(Secrets, directory.Trust));
        await FailsAsync("tls.untrusted", () => new LdapSignIn(Secrets, new()).TestAsync(provider, default));
        Assert.Empty(directory.Binds);
        using (var other = new FakeDirectory(host: "other.example.test"))
            await FailsAsync("tls.name", () => new LdapSignIn(Secrets, other.Trust).TestAsync(Provider(other, SignInKind.Ldap), default));
        provider.UserBase = "DC=elsewhere";
        await FailsAsync("ldap.base-missing", () => ldap.TestAsync(provider, default));
        provider.UserBase = "OU=Groups,DC=example,DC=test";
        await FailsAsync("ldap.no-people", () => ldap.TestAsync(provider, default));
        (provider.UserBase, provider.GroupBase) = ("DC=example,DC=test", "OU=Staff,DC=example,DC=test");
        await FailsAsync("ldap.no-groups", () => ldap.TestAsync(provider, default));
        directory.Hidden = ["objectGUID"];
        await FailsAsync("ldap.id-missing", () => ldap.TestAsync(provider, default));
        provider.Secret = Secrets.Protect("wrong");
        await FailsAsync("ldap.bind-rejected", () => ldap.TestAsync(provider, default));
    }

    [Theory]
    [InlineData("dc01.example.com", "ldaps://dc01.example.com")]
    [InlineData(" LDAPS://DC01.example.com:636/ ", "ldaps://dc01.example.com")]
    [InlineData("ldap://10.0.0.1:1389", "ldap://10.0.0.1:1389")]
    [InlineData("ldaps://[fd00::1]:1636", "ldaps://[fd00::1]:1636")]
    public void Server_addresses_are_normalized(string value, string expected) => Assert.Equal(expected, SsoSettings.Server(value));

    [Theory]
    [InlineData("")]
    [InlineData("https://dc01.example.com")]
    [InlineData("ldaps://user:pass@dc01.example.com")]
    [InlineData("ldaps://dc01.example.com/DC=example")]
    [InlineData("ldaps://dc01.example.com?x")]
    public void Other_addresses_are_refused(string value) => Assert.Throws<UserError>(() => SsoSettings.Server(value));

    [Fact]
    public void Guessing_stops_after_five_attempts()
    {
        var time = new Ahead();
        var guard = new PasswordGuard(time);
        for (var i = 0; i < PasswordGuard.Limit; i++) Assert.True(guard.TryBegin("a"));
        Assert.False(guard.TryBegin("a"));
        Assert.True(guard.TryBegin("b"));
        time.By = PasswordGuard.Window;
        Assert.True(guard.TryBegin("a"));
        guard.Clear("a");
        for (var i = 0; i < PasswordGuard.Limit; i++) Assert.True(guard.TryBegin("a"));
    }

    private sealed class Ahead : TimeProvider
    {
        public TimeSpan By;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero) + By;
    }
}
