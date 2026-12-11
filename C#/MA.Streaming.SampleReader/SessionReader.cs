// <copyright file="SessionReader.cs" company="Motion Applied Ltd.">
// Copyright (c) Motion Applied Ltd.</copyright>

using Google.Protobuf.Collections;

using Grpc.Core;

using MA.Streaming.API;
using MA.Streaming.OpenData;

namespace MA.Streaming.SampleReader;

/// <summary>
///     Reads the packets of a single session and prints each periodic, row and synchro data sample to the console.
/// </summary>
internal class SessionReader
{
    // Packet type names used to pick out each kind of data ("PeriodicData", "RowData", "SynchroData").
    private static readonly string PeriodicDataPacketType = nameof(PeriodicDataPacket).Replace(nameof(Packet), string.Empty);
    private static readonly string RowDataPacketType = nameof(RowDataPacket).Replace(nameof(Packet), string.Empty);
    private static readonly string SynchroDataPacketType = nameof(SynchroDataPacket).Replace(nameof(Packet), string.Empty);
    private readonly SessionManagementService.SessionManagementServiceClient sessionManagementServiceClient;
    private readonly ConnectionManagerService.ConnectionManagerServiceClient connectionManagerServiceClient;

    private readonly DataFormatManagerService.DataFormatManagerServiceClient dataFormatManagerServiceClient;

    private readonly PacketReaderService.PacketReaderServiceClient packetReaderServiceClient;

    public SessionReader(
        SessionManagementService.SessionManagementServiceClient sessionManagementServiceClient,
        ConnectionManagerService.ConnectionManagerServiceClient connectionManagerServiceClient,
        DataFormatManagerService.DataFormatManagerServiceClient dataFormatManagerServiceClient,
        PacketReaderService.PacketReaderServiceClient packetReaderServiceClient)
    {
        this.sessionManagementServiceClient = sessionManagementServiceClient;
        this.connectionManagerServiceClient = connectionManagerServiceClient;
        this.dataFormatManagerServiceClient = dataFormatManagerServiceClient;
        this.packetReaderServiceClient = packetReaderServiceClient;
    }

    /// <summary>
    ///     Opens a connection to the session and prints every periodic, row and synchro sample until the session ends
    ///     or <paramref name="cancellationToken" /> is cancelled.
    /// </summary>
    /// <param name="sessionKey">The key of the session to read.</param>
    /// <param name="dataSource">The data source the session belongs to.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A task that completes when reading stops.</returns>
    public async Task StartReadingSession(string sessionKey, string dataSource, CancellationToken cancellationToken)
    {
        // Step 1: fetch the session's stream layout and current offsets, which tell us where to start reading.
        var sessionInfoResponse = await this.sessionManagementServiceClient.GetSessionInfoAsync(
            new GetSessionInfoRequest
            {
                SessionKey = sessionKey
            },
            new CallOptions(cancellationToken: cancellationToken));

        // Step 2: create a connection (a Kafka consumer under the hood) starting from the session's offsets.
        // The main stream carries the data; the essentials stream carries key information such as metadata.
        var connectionInfoResponse = await this.connectionManagerServiceClient.NewConnectionAsync(
            new NewConnectionRequest
            {
                Details = new ConnectionDetails
                {
                    ConsumerGroup = "SampleReaderGroup",
                    DataSource = dataSource,
                    EssentialsOffset = sessionInfoResponse.EssentialsOffset,
                    ExcludeMainStream = false,
                    MainOffset = sessionInfoResponse.MainOffset,
                    SessionKey = sessionKey,
                    StreamOffsets =
                    {
                        sessionInfoResponse.TopicPartitionOffsets.Values
                    },
                    Streams =
                    {
                        sessionInfoResponse.Streams
                    }
                }
            },
            new CallOptions(cancellationToken: cancellationToken));

        // Step 3: open a server-streaming call that delivers batches of packets for that connection.
        var packetStreamResponse = this.packetReaderServiceClient.ReadPackets(
            new ReadPacketsRequest
            {
                Connection = connectionInfoResponse.Connection
            },
            new CallOptions(cancellationToken: cancellationToken));

        await foreach (var packetsResponse in packetStreamResponse.ResponseStream.ReadAllAsync(cancellationToken))
        {
            foreach (var packetResponse in packetsResponse.Response)
            {
                // Packets are generic envelopes; the type name says how to parse the payload.
                // Anything that isn't periodic, row or synchro data is skipped.
                var packet = packetResponse.Packet;
                if (string.Equals(packet.Type, PeriodicDataPacketType))
                {
                    await this.PrintPeriodicPacketAsync(PeriodicDataPacket.Parser.ParseFrom(packet.Content), cancellationToken);
                }
                else if (string.Equals(packet.Type, RowDataPacketType))
                {
                    await this.PrintRowPacketAsync(RowDataPacket.Parser.ParseFrom(packet.Content), cancellationToken);
                }
                else if (string.Equals(packet.Type, SynchroDataPacketType))
                {
                    await this.PrintSynchroPacketAsync(SynchroDataPacket.Parser.ParseFrom(packet.Content), cancellationToken);
                }
            }
        }
    }

    // Prints a nanosecond-since-epoch timestamp with a sample value.
    private static void PrintSample(ulong timestampNs, string parameterIdentifier, double value)
    {
        // Convert nanoseconds to .NET ticks (1 tick = 100 ns).
        var timestamp = DateTimeOffset.UnixEpoch.AddTicks((long)(timestampNs / 100));

        Console.WriteLine($"[{timestamp}] {parameterIdentifier}: {value}");
    }

    // Periodic data: column i holds the samples for parameter i, evenly spaced in time.
    private async Task PrintPeriodicPacketAsync(PeriodicDataPacket packet, CancellationToken cancellationToken)
    {
        var parameterIdentifiers = await this.GetParameterIdentifiersAsync(packet.DataFormat, cancellationToken);
        if (parameterIdentifiers is null)
        {
            return;
        }

        for (var i = 0; i < parameterIdentifiers.Count; i++)
        {
            var column = packet.Columns[i];
            for (var j = 0; j < column.DoubleSamples.Samples.Count; j++)
            {
                // Samples are evenly spaced: timestamp = start + interval * index (nanoseconds).
                PrintSample(packet.StartTime + packet.Interval * (ulong)j, parameterIdentifiers[i], column.DoubleSamples.Samples[j].Value);
            }
        }
    }

    // Row data: each row has its own timestamp and holds one sample for every parameter, so the nesting is
    // the reverse of periodic data.
    private async Task PrintRowPacketAsync(RowDataPacket packet, CancellationToken cancellationToken)
    {
        var parameterIdentifiers = await this.GetParameterIdentifiersAsync(packet.DataFormat, cancellationToken);
        if (parameterIdentifiers is null)
        {
            return;
        }

        for (var rowIndex = 0; rowIndex < packet.Rows.Count; rowIndex++)
        {
            var row = packet.Rows[rowIndex];
            var timestampNs = packet.Timestamps[rowIndex];

            // Sample i in the row belongs to parameter i.
            for (var i = 0; i < parameterIdentifiers.Count; i++)
            {
                PrintSample(timestampNs, parameterIdentifiers[i], row.DoubleSamples.Samples[i].Value);
            }
        }
    }

    // Synchro data: like periodic data (one column per parameter) but the spacing varies. Each sample's time is
    // the previous sample's time plus its interval, so the timestamps are built up as a running total.
    private async Task PrintSynchroPacketAsync(SynchroDataPacket packet, CancellationToken cancellationToken)
    {
        var parameterIdentifiers = await this.GetParameterIdentifiersAsync(packet.DataFormat, cancellationToken);
        if (parameterIdentifiers is null)
        {
            return;
        }

        for (var i = 0; i < parameterIdentifiers.Count; i++)
        {
            var column = packet.Columns[i];

            // The first sample is at StartTime; each column has one more sample than there are intervals.
            var timestampNs = packet.StartTime;
            for (var j = 0; j < column.DoubleSamples.Samples.Count; j++)
            {
                if (j > 0)
                {
                    timestampNs += packet.Intervals[j - 1];
                }

                PrintSample(timestampNs, parameterIdentifiers[i], column.DoubleSamples.Samples[j].Value);
            }
        }
    }

    // Works out which parameters a packet's samples belong to. A packet either carries the list inline
    // or references a data format whose parameter list must be looked up. Returns null if neither is present.
    private async Task<RepeatedField<string>?> GetParameterIdentifiersAsync(SampleDataFormat dataFormat, CancellationToken cancellationToken)
    {
        switch (dataFormat.FormatCase)
        {
            case SampleDataFormat.FormatOneofCase.DataFormatIdentifier:
                var response = await this.dataFormatManagerServiceClient.GetParametersListAsync(
                    new GetParametersListRequest
                    {
                        DataFormatIdentifier = dataFormat.DataFormatIdentifier
                    },
                    new CallOptions(cancellationToken: cancellationToken));

                return response.Parameters;
            case SampleDataFormat.FormatOneofCase.ParameterIdentifiers:
                return dataFormat.ParameterIdentifiers.ParameterIdentifiers;
            default:
                // No format information, so the samples can't be mapped to parameters.
                return null;
        }
    }
}