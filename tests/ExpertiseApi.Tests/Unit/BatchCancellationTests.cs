using System.Net;
using System.Net.Http.Json;
using ExpertiseApi.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace ExpertiseApi.Tests.Unit;

/// <summary>
/// Regression test for #58: a batch request cancelled mid-flight must not write a
/// 207 JSON response body. By the time OperationCanceledException is raised the
/// client has almost always disconnected and Kestrel has already aborted the
/// connection, so the endpoint must let the exception propagate instead of
/// catching it and serializing a response nobody can read.
/// </summary>
[Collection("SequentialApiFactory")]
public class BatchCancellationTests
{
    // Same unreachable stub connection as HealthEndpointTests / HostOptionsConfigurationTests:
    // the embedding phase fails before any repository or database call, so no socket opens.
    private const string UnreachableConnectionString =
        "Host=127.0.0.1;Port=1;Database=stub;Username=stub;Password=stub;Timeout=2;Command Timeout=2";

    private sealed class CancellingBatchFactory : ApiFactory
    {
        public CancellingBatchFactory() : base(UnreachableConnectionString)
        {
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(
                    d => d.ServiceType == typeof(IEmbeddingGenerator<string, Embedding<float>>));
                if (descriptor is not null)
                    services.Remove(descriptor);

                var generator = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
                generator.GenerateAsync(
                        Arg.Any<IEnumerable<string>>(),
                        Arg.Any<EmbeddingGenerationOptions?>(),
                        Arg.Any<CancellationToken>())
                    .Returns<Task<GeneratedEmbeddings<Embedding<float>>>>(_ =>
                        Task.FromException<GeneratedEmbeddings<Embedding<float>>>(
                            new OperationCanceledException("simulated client disconnect")));

                services.AddSingleton(generator);
            });
        }
    }

    [Fact]
    public async Task Batch_CancelledDuringEmbedding_LetsCancellationPropagateInsteadOf207()
    {
        using var factory = new CancellingBatchFactory();
        using var client = TestHelpers.CreateAuthenticatedClient(factory);

        var item = new
        {
            domain = "batch-cancel-domain",
            title = "cancelled item",
            body = "cancelled item body",
            entryType = "Pattern",
            severity = "Info",
            source = "test",
        };

        HttpResponseMessage? response = null;
        Exception? thrown = null;
        try
        {
            response = await client.PostAsJsonAsync("/expertise/batch", new[] { item });
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        if (thrown is not null)
        {
            // The framework handled the propagated cancellation (connection reset /
            // 499 / client-side TaskCanceledException). That is the desired contract.
            return;
        }

        using (response)
        {
            response!.StatusCode.Should().NotBe(
                HttpStatusCode.MultiStatus,
                "a cancelled batch must let OperationCanceledException propagate instead of writing a 207 JSON body");
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("Request was cancelled.");
        }
    }
}
