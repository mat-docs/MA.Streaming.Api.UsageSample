// <copyright file="Program.cs" company="Motion Applied Ltd.">
// Copyright (c) Motion Applied Ltd.</copyright>

using System.Collections.Concurrent;

using MA.Common;
using MA.Streaming.Abstraction;
using MA.Streaming.API;
using MA.Streaming.Core;
using MA.Streaming.Core.Configs;
using MA.Streaming.Core.Routing;
using MA.Streaming.Proto.Client.Local;
using MA.Streaming.Proto.ServerComponent;

namespace MA.Streaming.SampleReader;

/// <summary>
///     Sample console app showing how to read live data with the Stream API.
///     It connects to Kafka, finds (or waits for) a live session on a data source and prints every
///     periodic sample it receives. Press Ctrl+C to exit.
/// </summary>
internal static class Program
{
    // Reads the packets of a session; shared so the session event handlers can start reads.
    private static SessionReader? sessionReader;

    // Cancelled on Ctrl+C. Each session's token is linked to it, so exiting stops every read.
    private static readonly CancellationTokenSource AppCancellationTokenSource = new();

    // Running reads keyed by session key, each with its own token so one session can be stopped independently.
    private static readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, Task Task)> ActiveReads = new();

    public static async Task Main()
    {
        // Configure the Stream API: topic-based streams, Kafka broker address, and no extra security/tuning options.
        // The client hosts its own in-process gRPC server (default port 13579). The writer sample uses the default,
        // so this app uses a different port to let both run on the same machine at once.
        var streamingApiConfig = new StreamingApiConfiguration(StreamCreationStrategy.TopicBased, "localhost:9094", [], streamApiPort: 13580);
        var streamingApiClient = StreamingApiClientFactory.Create(
            streamingApiConfig,
            new CancellationTokenSourceProvider(),
            new KafkaBrokerAvailabilityChecker(),
            new LoggingDirectoryProvider("./logs"),
            new ConsoleLogger());

        // Connects to the broker and prepares the individual service clients below.
        await streamingApiClient.InitialiseAsync();

        // Name of the data source to read from.
        const string DataSource = "Default";

        // Each client wraps one gRPC service of the Stream API.
        var sessionManagementClient = streamingApiClient.GetSessionManagementClient();
        var connectionManagementClient = streamingApiClient.GetConnectionManagerClient();
        var dataFormatClient = streamingApiClient.GetDataFormatManagerClient();
        var packetReader = streamingApiClient.GetPacketReaderClient();

        // Subscribe to session start/stop notifications so sessions that begin after startup are picked up.
        var sessionNotifier = new SessionNotifier(sessionManagementClient);
        sessionReader = new SessionReader(sessionManagementClient, connectionManagementClient, dataFormatClient, packetReader);
        sessionNotifier.NewSessionStarted += OnNewSessionStarted;
        sessionNotifier.SessionEnded += OnSessionStopped;
        sessionNotifier.SubscribeToSessionEvents(DataSource);

        // A session may already be running before this app started, so look for one now.
        var currentSessionResponse = await sessionManagementClient.GetCurrentSessionsAsync(
            new GetCurrentSessionsRequest
            {
                DataSource = DataSource
            });

        var sessionKey = string.Empty;
        if (currentSessionResponse.SessionKeys.Count > 0)
        {
            var key = currentSessionResponse.SessionKeys.Last(); // Get the last session key (the most recent one)
            var sessionInfoResponse = await sessionManagementClient.GetSessionInfoAsync(
                new GetSessionInfoRequest
                {
                    SessionKey = key
                });

            // Only attach to the session if it is still live (not yet complete).
            if (!sessionInfoResponse.IsComplete)
            {
                sessionKey = key;
            }
        }

        if (!string.IsNullOrEmpty(sessionKey))
        {
            Console.WriteLine($"Found an active session with key: {sessionKey}. Starting to read data from it...");

            StartReading(sessionKey, DataSource);
        }
        else
        {
            Console.WriteLine("No active sessions found. Waiting for new sessions.");
        }

        // Block until the user presses Ctrl+C, then shut down cleanly.
        using var exitCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // prevent immediate process termination
            exitCts.Cancel();
        };

        try
        {
            await Task.Delay(Timeout.Infinite, exitCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown
        }

        // Shutdown: stop all active reads and wait for them to finish, then unsubscribe.
        // Each read's task handles its own cancellation and disposes its own token.
        await AppCancellationTokenSource.CancelAsync();
        await Task.WhenAll(ActiveReads.Values.Select(read => read.Task));

        AppCancellationTokenSource.Dispose();
        sessionNotifier.UnsubscribeFromSessionEvents(DataSource);
        sessionNotifier.NewSessionStarted -= OnNewSessionStarted;
        sessionNotifier.SessionEnded -= OnSessionStopped;

        // Stops the in-process Stream API server and gRPC channel so consumers disconnect cleanly.
        streamingApiClient.Shutdown();
    }

    /// <summary>
    ///     Starts reading a live session
    /// </summary>
    private static void OnNewSessionStarted(object? _, SessionEventArgs e)
    {
        Console.WriteLine($"New session started with key: {e.SessionKey} for data source: {e.DataSource}");
        StartReading(e.SessionKey, e.DataSource);
    }

    /// <summary>
    ///     Cancels the read for the session that has stopped; the other sessions are unaffected.
    /// </summary>
    private static void OnSessionStopped(object? _, SessionEventArgs e)
    {
        Console.WriteLine($"Session stopped with key: {e.SessionKey} for data source: {e.DataSource}");
        if (!ActiveReads.TryGetValue(e.SessionKey, out var read))
        {
            return;
        }

        // Not disposed here: the read's own task disposes the token once it has finished with it.
        try
        {
            read.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The read already finished and cleaned up on its own.
        }
    }

    /// <summary>
    ///     Starts reading a session on a background task with its own cancellation token, linked to the app token
    ///     so Ctrl+C also stops it.
    /// </summary>
    private static void StartReading(string sessionKey, string dataSource)
    {
        if (sessionReader is null)
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(AppCancellationTokenSource.Token);
        var task = Task.Run(
            async () =>
            {
                try
                {
                    await sessionReader.StartReadingSession(sessionKey, dataSource, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Expected when the session stops or the app exits.
                }
                finally
                {
                    // Clean up only once the reader has finished with the token.
                    ActiveReads.TryRemove(sessionKey, out _);
                    cts.Dispose();
                }
            },
            cts.Token);

        ActiveReads[sessionKey] = (cts, task);
    }
}