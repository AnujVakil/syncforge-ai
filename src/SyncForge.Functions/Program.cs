using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Hosting;
using SyncForge.Infrastructure;

var builder = FunctionsApplication.CreateBuilder(args);
builder.Services.AddSyncForge(builder.Configuration);
builder.Build().Run();
