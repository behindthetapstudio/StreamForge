using Azure.Identity;
using Azure.Messaging.ServiceBus;
using StreamForge.Contracts;

namespace StreamForge.Api.Services;

// Episode 5: the API doesn't process videos. It drops a message on Service Bus and returns at once.
public class Messaging : IAsyncDisposable
{
    private readonly ServiceBusClient _client;
    private readonly ServiceBusSender _uploaded;

    public Messaging(IConfiguration config)
    {
        var ns = config["ServiceBus:Namespace"];      // e.g. sb-streamforge-xxxx.servicebus.windows.net
        _client = string.IsNullOrEmpty(ns)
            ? new ServiceBusClient(config.GetConnectionString("ServiceBus"))   // local emulator
            : new ServiceBusClient(ns, new DefaultAzureCredential());
        _uploaded = _client.CreateSender(Queues.VideoUploaded);
    }

    public Task VideoUploadedAsync(string videoId) =>
        _uploaded.SendMessageAsync(new ServiceBusMessage(BinaryData.FromObjectAsJson(new VideoUploaded(videoId)))
        {
            MessageId = videoId,              // the pipeline uses the video id as its instance id, so a repeat is harmless
            ContentType = "application/json"
        });

    public async ValueTask DisposeAsync() { await _uploaded.DisposeAsync(); await _client.DisposeAsync(); }
}
