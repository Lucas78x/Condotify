using System.Net;
using System.Net.Http.Json;
using Condotify.Components.LicenseModules;
using Condotify.Components.Pages;
using Condotify.Models;
using Condotify.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor.Services;

namespace Condotify.Web.Tests;

public sealed class PortalLoadingTests
{
    [Fact]
    public async Task ReadOnlyCredentials_ShowResidentsWithoutAdministrativeSetupAdvice()
    {
        var html = await Render<CredentialsModule>(new() { ["LicenseId"] = Guid.NewGuid() },
            _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new { residentName = "Ana Lima" } }) });

        Assert.Contains("Ana Lima", html);
        Assert.DoesNotContain("Cadastre um morador", html);
        Assert.DoesNotContain("ative ao menos um equipamento", html);
        Assert.DoesNotContain("Nova credencial", html);
    }

    [Fact]
    public async Task UnavailableCredentials_DoNotShowZeroCountsOrSuggestChangingFilters()
    {
        var html = await Render<CredentialsModule>(new() { ["LicenseId"] = Guid.NewGuid() }, _ => Unavailable());
        Assert.Contains("Serviço indisponível", html);
        Assert.DoesNotContain("Nenhuma credencial encontrada", html);
        Assert.DoesNotContain(">0<", html);
        Assert.Contains("Atualizar credenciais", html);
    }

    [Fact]
    public async Task WorkspaceRoot_OpensCredentialsForUserWithoutDashboardAccess()
    {
        var html = await Render<LicenseWorkspace>(new() { ["LicenseUrlKey"] = "jardins" },
            path => new(HttpStatusCode.OK)
            {
                Content = path.EndsWith("/administration")
                    ? JsonContent.Create(new { currentAccess = new { permissions = (long)LicensePermission.ViewCredentials } })
                    : path.EndsWith("/credentials")
                        ? JsonContent.Create(Array.Empty<CredentialRowViewModel>())
                        : JsonContent.Create(new { id = Guid.NewGuid(), urlKey = "jardins" })
            });
        Assert.Contains("Credenciais de acesso", html);
        Assert.DoesNotContain("não possui permissão", html);
    }

    [Fact]
    public async Task PermissionLookupFailure_ShowsServiceErrorInsteadOfDenyingAccess()
    {
        var html = await Render<LicenseWorkspace>(new() { ["LicenseUrlKey"] = "jardins" },
            path => path.EndsWith("/administration") ? Unavailable() :
                new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = Guid.NewGuid(), urlKey = "jardins" }) });

        Assert.Contains("Serviço indisponível", html);
        Assert.DoesNotContain("não possui permissão", html);
        Assert.Contains("Tentar novamente", html);
    }

    private static HttpResponseMessage Unavailable() =>
        new(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { message = "Serviço indisponível" }) };

    private static async Task<string> Render<T>(Dictionary<string, object?> parameters, Func<string, HttpResponseMessage> respond)
        where T : IComponent
    {
        var services = new ServiceCollection().AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IHttpClientFactory>(new TestClientFactory(respond))
            .AddSingleton<ISessionContextProvider, TestSession>()
            .AddSingleton<NavigationManager, TestNavigation>()
            .AddSingleton<IJSRuntime, NoJs>()
            .AddScoped<PortalLicenseContext>().AddScoped<CondotifyApiClient>();
        services.AddMudServices();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var component = await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters));
            return WebUtility.HtmlDecode(component.ToHtmlString());
        });
    }

    private sealed class TestClientFactory(Func<string, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request.RequestUri!.AbsolutePath));
    }

    private sealed class TestSession : ISessionContextProvider
    {
        public ValueTask<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask<string?> GetEnterpriseIdAsync(CancellationToken cancellationToken = default) => default;
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://localhost/", "https://localhost/condominios/jardins");
    }

    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken token, object?[]? args) => default;
    }
}
