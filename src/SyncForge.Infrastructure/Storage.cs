using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SyncForge.Infrastructure;

public class PayloadStore(BlobContainerClient container)
{
    public async Task<string> Put(string name, byte[] bytes, CancellationToken cancel)
    {
        await container.CreateIfNotExistsAsync(cancellationToken: cancel);
        await container.GetBlobClient(name).UploadAsync(BinaryData.FromBytes(bytes), overwrite: true, cancellationToken: cancel);
        return name;
    }

    public async Task<bool> Exists(CancellationToken cancel) =>
        (await container.ExistsAsync(cancel)).Value;

    public async Task<byte[]> Get(string name, CancellationToken cancel) =>
        (await container.GetBlobClient(name).DownloadContentAsync(cancel)).Value.Content.ToArray();
}

public static class InfrastructureSetup
{
    public const string QueueName = "syncforge-processing";

    public static IServiceCollection AddSyncForge(this IServiceCollection services, IConfiguration configuration)
    {
        var sql = configuration.GetConnectionString("Sql") ??
            throw new InvalidOperationException("Configure ConnectionStrings__Sql.");
        var storage = configuration["AzureWebJobsStorage"] ?? "UseDevelopmentStorage=true";
        services.AddDbContext<SyncDb>(options => options.UseSqlServer(sql));
        services.AddSingleton(new PayloadStore(new BlobContainerClient(storage, "syncforge-payloads")));
        services.AddSingleton(new QueueClient(storage, QueueName, new QueueClientOptions
        {
            MessageEncoding = QueueMessageEncoding.Base64
        }));
        services.AddScoped<Pipeline>();
        services.AddScoped<SftpExchange>();
        services.AddSingleton<IAssistant, MappingAssistant>();
        services.AddIntegrationTelemetry(configuration);
        return services;
    }
}
