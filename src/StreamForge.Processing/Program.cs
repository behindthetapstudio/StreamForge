using Azure.AI.ContentSafety;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Storage.Blobs;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StreamForge.Data;
using StreamForge.Processing;

// Episode 5: the pipeline lives in Azure Functions (Flex Consumption: pay per run, generous free grant).
var builder = FunctionsApplication.CreateBuilder(args);
var cfg = builder.Configuration;
var credential = new DefaultAzureCredential();

builder.Services.AddStreamForgeData(cfg);

builder.Services.AddSingleton(_ => cfg["Storage:BlobUrl"] is { Length: > 0 } url
    ? new BlobServiceClient(new Uri(url), credential)
    : new BlobServiceClient(cfg.GetConnectionString("Storage") ?? "UseDevelopmentStorage=true"));

// The pipeline sends work to the transcoder with the same Service Bus namespace its triggers use.
builder.Services.AddSingleton(_ => cfg["ServiceBus:fullyQualifiedNamespace"] is { Length: > 0 } ns
    ? new ServiceBusClient(ns, credential)
    : new ServiceBusClient(cfg["ServiceBus"]));

// Optional AI services: each step is skipped (not failed) when its service isn't configured yet.
if (cfg["ContentSafety:Endpoint"] is { Length: > 0 } cs)
    builder.Services.AddSingleton(new ContentSafetyClient(new Uri(cs), credential));
if (cfg["Search:Endpoint"] is { Length: > 0 } search)
    builder.Services.AddSingleton(new SearchIndexClient(new Uri(search), credential));

builder.Services.AddHttpClient("speech");
builder.Services.AddSingleton(new Pipeline.Settings(cfg["Speech:Endpoint"], credential));

builder.Build().Run();
