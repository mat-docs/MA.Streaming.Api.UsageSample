// <copyright file="SessionNotifier.cs" company="Motion Applied Ltd.">
// Copyright (c) Motion Applied Ltd.</copyright>

using System.Collections.Concurrent;

using Grpc.Core;

using MA.Streaming.API;

namespace MA.Streaming.SampleReader;

/// <summary>
///     Wraps the Stream API's server-streaming session notifications and exposes them as plain .NET events.
/// </summary>
internal class SessionNotifier
{
    private readonly SessionManagementService.SessionManagementServiceClient sessionManagementServiceClient;

    // One entry per subscribed data source: the two background reader tasks and the token used to stop them.
    private readonly ConcurrentDictionary<string, (Task startSessionNotificationTask, Task stopSessionNotificationTask, CancellationTokenSource cts)> activeStreams =
        new();

    public SessionNotifier(SessionManagementService.SessionManagementServiceClient sessionManagementServiceClient)
    {
        this.sessionManagementServiceClient = sessionManagementServiceClient;
    }

    /// <summary>Raised when a new session starts on a subscribed data source.</summary>
    public event EventHandler<SessionEventArgs>? NewSessionStarted;

    /// <summary>Raised when a session ends on a subscribed data source.</summary>
    public event EventHandler<SessionEventArgs>? SessionEnded;

    /// <summary>
    ///     Starts listening for session start and stop notifications on the given data source.
    ///     Does nothing if already subscribed to that data source.
    /// </summary>
    /// <param name="dataSource">The data source to watch.</param>
    public void SubscribeToSessionEvents(string dataSource)
    {
        if (this.activeStreams.ContainsKey(dataSource))
        {
            return;
        }

        // Open the two server-streaming gRPC calls (start and stop notifications).
        var sessionStartNotificationResponse = this.sessionManagementServiceClient.GetSessionStartNotification(
            new GetSessionStartNotificationRequest
            {
                DataSource = dataSource
            });

        var sessionStopNotificationResponse = this.sessionManagementServiceClient.GetSessionStopNotification(
            new GetSessionStopNotificationRequest
            {
                DataSource = dataSource
            });

        // Read each stream on its own background task; one token cancels both.
        var cts = new CancellationTokenSource();
        var startSessionReadingTask = Task.Run(async () => await this.StartReadingSessionStartNotificationStream(sessionStartNotificationResponse, cts.Token), cts.Token);
        var stopSessionReadingTask = Task.Run(async () => await this.StartReadingSessionStopNotificationStream(sessionStopNotificationResponse, cts.Token), cts.Token);
        this.activeStreams[dataSource] = (startSessionReadingTask, stopSessionReadingTask, cts);
    }

    /// <summary>
    ///     Stops listening for notifications on the given data source and waits for the reader tasks to finish.
    ///     Does nothing if not subscribed.
    /// </summary>
    /// <param name="dataSource">The data source to stop watching.</param>
    public void UnsubscribeFromSessionEvents(string dataSource)
    {
        if (!this.activeStreams.TryRemove(dataSource, out var streamInfo))
        {
            return;
        }

        streamInfo.cts.Cancel();
        try
        {
            Task.WaitAll(streamInfo.startSessionNotificationTask, streamInfo.stopSessionNotificationTask);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is TaskCanceledException))
        {
            // Ignore TaskCanceledException
        }
    }

    // Reads the session-start stream until cancelled, raising NewSessionStarted for each notification.
    private async Task StartReadingSessionStartNotificationStream(AsyncServerStreamingCall<GetSessionStartNotificationResponse> call, CancellationToken cancellationToken)
    {
        await foreach (var response in call.ResponseStream.ReadAllAsync(cancellationToken))
        {
            this.NewSessionStarted?.Invoke(this, new SessionEventArgs(response.SessionKey, response.DataSource));
        }
    }

    // Reads the session-stop stream until cancelled, raising SessionEnded for each notification.
    private async Task StartReadingSessionStopNotificationStream(AsyncServerStreamingCall<GetSessionStopNotificationResponse> call, CancellationToken cancellationToken)
    {
        await foreach (var response in call.ResponseStream.ReadAllAsync(cancellationToken))
        {
            this.SessionEnded?.Invoke(this, new SessionEventArgs(response.SessionKey, response.DataSource));
        }
    }
}