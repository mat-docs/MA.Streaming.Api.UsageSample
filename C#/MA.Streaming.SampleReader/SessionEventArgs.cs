// <copyright file="SessionEventArgs.cs" company="Motion Applied Ltd.">
// Copyright (c) Motion Applied Ltd.</copyright>

namespace MA.Streaming.SampleReader;

/// <summary>Event data raised when a session starts or ends on a data source.</summary>
internal class SessionEventArgs : EventArgs
{
    public SessionEventArgs(string sessionKey, string dataSource)
    {
        this.SessionKey = sessionKey;
        this.DataSource = dataSource;
    }

    /// <summary>Gets the unique key identifying the session.</summary>
    public string SessionKey { get; }

    /// <summary>Gets the name of the data source the session belongs to.</summary>
    public string DataSource { get; }
}