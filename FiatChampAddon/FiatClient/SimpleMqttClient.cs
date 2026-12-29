using System.Collections.Concurrent;
using MQTTnet;
using MQTTnet.Formatter;
using Serilog;

namespace FiatChamp;

/// <summary>
/// Keeps the connection to the MQTT server alive. Messages and subscriptions wait until there is a connection.
/// </summary>
public class SimpleMqttClient
{
  private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

  private readonly string _server;
  private readonly string _user;
  private readonly string _pass;
  private readonly string _clientId;
  private readonly bool _useTls;
  private readonly IMqttClient _mqttClient;
  private readonly int? _port;

  private readonly ConcurrentQueue<MqttApplicationMessage> _messages = new();
  private readonly ConcurrentQueue<string> _newTopics = new();
  private readonly List<string> _topics = new();
  private readonly SemaphoreSlim _work = new(0);

  public SimpleMqttClient(string server, int? port, string user, string pass, string clientId, bool useTls = false)
  {
    _server = server;
    _port = port;
    _user = user;
    _pass = pass;
    _clientId = clientId;
    _useTls = useTls;
    _mqttClient = new MqttClientFactory().CreateMqttClient();
  }
  
  public Task Connect()
  {
    var mqttClientOptions = new MqttClientOptionsBuilder()
      .WithProtocolVersion(MqttProtocolVersion.V311)
      .WithCleanSession()
      .WithClientId(_clientId)
      .WithTcpServer(_server, _port);
    
    if (string.IsNullOrWhiteSpace(_user) || string.IsNullOrWhiteSpace(_pass))
    {
      Log.Warning("Mqtt User/Password is EMPTY.");
    }
    else
    {
      mqttClientOptions.WithCredentials(_user, _pass);
    }

    if (_useTls)
    {
      mqttClientOptions.WithTlsOptions(tls => tls.UseTls());
    }

    var options = mqttClientOptions.Build();
    _ = Task.Run(() => KeepConnected(options));

    return Task.CompletedTask;
  }

  private async Task KeepConnected(MqttClientOptions options)
  {
    while (true)
    {
      try
      {
        if (!_mqttClient.IsConnected)
        {
          await Open(options);
        }

        while (_newTopics.TryPeek(out var topic))
        {
          await _mqttClient.SubscribeAsync(topic);
          _topics.Add(topic);
          _newTopics.TryDequeue(out _);
        }

        while (_messages.TryPeek(out var message))
        {
          await _mqttClient.PublishAsync(message);
          _messages.TryDequeue(out _);
        }
      }
      catch (Exception e)
      {
        Log.Information("Mqtt connection failed: {0}", e);
        await Task.Delay(ReconnectDelay);
        continue;
      }

      await _work.WaitAsync(CheckInterval);
    }
  }

  private async Task Open(MqttClientOptions options)
  {
    var result = await _mqttClient.ConnectAsync(options);

    if (result.ResultCode != MqttClientConnectResultCode.Success)
    {
      throw new Exception($"The server refused the connection: {result.ResultCode}");
    }

    foreach (var topic in _topics)
    {
      await _mqttClient.SubscribeAsync(topic);
    }

    Log.Information("Mqtt connection successful");
  }
  
  public Task Sub(string topic, Func<string, Task> callback)
  {
    _mqttClient.ApplicationMessageReceivedAsync += async args =>
    {
      var msg = args.ApplicationMessage;

      if (msg.Topic == topic)
      {
        try
        {
          await callback(msg.ConvertPayloadToString());
        }
        catch (Exception e)
        {
          Log.Error("{0}", e);
        }
      }
    };

    _newTopics.Enqueue(topic);
    _work.Release();

    return Task.CompletedTask;
  }
  
  public Task Pub(string topic, string payload)
  {
    _messages.Enqueue(new MqttApplicationMessageBuilder()
      .WithTopic(topic)
      .WithPayload(payload)
      .WithRetainFlag()
      .Build());
    _work.Release();

    return Task.CompletedTask;
  }
}
