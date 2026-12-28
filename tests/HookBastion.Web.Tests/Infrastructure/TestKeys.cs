using System.Net.Http.Headers;
using HookBastion.Core.Keys;
using HookBastion.Web.Application;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HookBastion.Web.Tests.Infrastructure;

public static class TestKeys
{
    public static async Task<string> CreateKeyAsync(this HookBastionFactory factory, KeyScope scopes)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<KeyService>()
            .CreateAsync("test", scopes, TestContext.Current.CancellationToken);
    }

    public static HttpClient CreateClientWithKey(this HookBastionFactory factory, string key)
    {
        HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    public static async Task<HttpClient> CreateClientAsync(this HookBastionFactory factory, KeyScope scopes) =>
        factory.CreateClientWithKey(await factory.CreateKeyAsync(scopes));
}
