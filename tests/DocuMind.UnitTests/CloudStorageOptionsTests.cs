using DocuMind.Infrastructure.Ai;
using DocuMind.Infrastructure.Cloud;

namespace DocuMind.UnitTests;

public class CloudStorageOptionsTests
{
    private static bool IsValid(Action<CloudStorageOptions> change)
    {
        var options = new CloudStorageOptions();
        change(options);
        return new CloudStorageOptionsValidator().Validate(null, options).Succeeded;
    }

    [Fact]
    public void Everything_is_optional() => Assert.True(IsValid(_ => { }));

    [Fact]
    public void Empty_values_as_docker_compose_passes_them_count_as_not_set()
    {
        Assert.True(IsValid(o => (o.PublicUrl, o.TestServer, o.Dropbox.ClientId, o.Dropbox.ClientSecret) = ("", "", "", "")));
        Assert.False(new CloudClientOptions { ClientId = "", ClientSecret = "" }.IsConfigured);
    }

    [Fact]
    public void Half_a_configuration_stops_the_app_at_start_up()
    {
        Assert.False(IsValid(o => o.OneDrive.ClientId = "id"));
        Assert.False(IsValid(o => o.GoogleDrive.ClientSecret = "secret"));
        Assert.True(IsValid(o => (o.Dropbox.ClientId, o.Dropbox.ClientSecret) = ("id", "secret")));
    }

    [Theory]
    [InlineData("https://docs.example.com", true)]
    [InlineData("http://localhost:5217", true)]
    [InlineData("http://docs.example.com", false)]
    [InlineData("docs.example.com", false)]
    public void The_public_address_needs_https_unless_it_is_local(string url, bool valid) => Assert.Equal(valid, IsValid(o => o.PublicUrl = url));

    [Theory]
    [InlineData("http://127.0.0.1:5098", true)]
    [InlineData("http://localhost:5098", true)]
    [InlineData("http://cloud.example.com", false)]
    [InlineData("https://cloud.example.com", false)]
    public void The_test_server_must_be_on_this_machine(string url, bool valid) => Assert.Equal(valid, IsValid(o => o.TestServer = url));

    [Theory]
    [InlineData("common", true)]
    [InlineData("8eaef023-2b34-4da1-9baa-8bc8c9d6a490", true)]
    [InlineData("", false)]
    [InlineData("common/../other", false)]
    public void The_tenant_cannot_change_the_address(string tenant, bool valid) => Assert.Equal(valid, IsValid(o => o.OneDrive.Tenant = tenant));

    [Theory]
    [InlineData("graph.microsoft.com", true)]
    [InlineData("contoso-my.sharepoint.com", true)]
    [InlineData("my.microsoftpersonalcontent.com", true)]
    [InlineData("sharepoint.com.evil.example", false)]
    [InlineData("evilsharepoint.com", false)]
    [InlineData("api.openai.com", false)]
    public void Storage_hosts_have_their_own_list(string host, bool allowed) => Assert.Equal(allowed, EndpointPolicy.Matches(new CloudStorageOptions().EffectiveAllowedHosts, host, 443));

    [Fact]
    public void Storage_hosts_do_not_receive_ai_keys() =>
        Assert.Empty(CloudStorageOptions.DefaultAllowedHosts.Intersect(DocuMind.Infrastructure.AiOptions.DefaultAllowedHosts));
}
