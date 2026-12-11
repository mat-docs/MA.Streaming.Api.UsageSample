// <copyright file="Program.cs" company="Motion Applied Ltd.">
// Copyright (c) Motion Applied Ltd.</copyright>

using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

using MA.Common;
using MA.Streaming.Abstraction;
using MA.Streaming.API;
using MA.Streaming.Core;
using MA.Streaming.Core.Configs;
using MA.Streaming.Core.Routing;
using MA.Streaming.OpenData;
using MA.Streaming.Proto.Client.Local;
using MA.Streaming.Proto.ServerComponent;

namespace MA.Streaming.SampleWriter;

/// <summary>
///     Sample console app showing how to write live data with the Stream API.
///     It creates a session on a data source, publishes periodic, row and synchro data packets once per second and ends
///     the session on Ctrl+C.
///     Run it alongside MA.Streaming.SampleReader to see the samples arrive.
/// </summary>
internal static class Program
{
    private const string DataSource = "Default";

    // Name of the stream (Kafka topic) the data packets are written to.
    private const string Stream = "SampleStream";

    // Time between consecutive samples of a parameter, in nanoseconds (100 ms = 10 Hz).
    private const uint IntervalNs = 100_000_000;

    // Number of samples per parameter sent in each packet. One packet covers SamplesPerPacket * 100 ms (1 s here).
    private const int SamplesPerPacket = 10;

    // Row data: when each row is sent, as millisecond offsets from the start of the packet's one second window.
    // Rows carry their own timestamps, so they can be irregularly spaced (event-driven data).
    private static readonly int[] RowOffsetsMs = [0, 120, 250, 400, 650, 800];

    // Synchro data: the gap in milliseconds between each sample and the previous one (so 10 samples have 9 gaps).
    // The gaps vary like the time between engine revolutions as RPM changes.
    private static readonly uint[] SynchroIntervalsMs = [80, 90, 100, 110, 120, 120, 110, 100, 90];

    private static readonly string PeriodicDataPacketType = nameof(PeriodicDataPacket).Replace(nameof(Packet), string.Empty);
    private static readonly string RowDataPacketType = nameof(RowDataPacket).Replace(nameof(Packet), string.Empty);
    private static readonly string SynchroDataPacketType = nameof(SynchroDataPacket).Replace(nameof(Packet), string.Empty);

    public static async Task Main()
    {
        // Configure the Stream API: topic-based streams, Kafka broker address, and no extra security/tuning options.
        var streamingApiConfig = new StreamingApiConfiguration(StreamCreationStrategy.TopicBased, "localhost:9094", []);
        var streamingApiClient = StreamingApiClientFactory.Create(
            streamingApiConfig,
            new CancellationTokenSourceProvider(),
            new KafkaBrokerAvailabilityChecker(),
            new LoggingDirectoryProvider("./logs"),
            new ConsoleLogger());

        // Connects to the broker and prepares the individual service clients below.
        await streamingApiClient.InitialiseAsync();

        var sessionManagementClient = streamingApiClient.GetSessionManagementClient();
        var packetWriter = streamingApiClient.GetPacketWriterClient();

        // Step 1: create a session. Readers are notified of it and can start reading from it.
        var createSessionResponse = await sessionManagementClient.CreateSessionAsync(
            new CreateSessionRequest
            {
                DataSource = DataSource,
                Type = "Session",
                Version = 1,
                UtcOffset = new Duration
                {
                    Seconds = 0
                },
                Identifier = "sample-writer-session",
                Details =
                {
                    {
                        "Description", "Sample session written by MA.Streaming.SampleWriter"
                    }
                }
            });

        var sessionKey = createSessionResponse.SessionKey;
        Console.WriteLine($"Session {sessionKey} created. Writing data, press Ctrl+C to stop.");

        // Cancelled on Ctrl+C so the loop below can stop and end the session cleanly.
        using var exitCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // prevent immediate process termination
            exitCts.Cancel();
        };

        var packetCount = 0;
        try
        {
            // Step 2: send the session metadata ATLAS needs before it will interpret any data.
            await WritePacketToBothStreamsAsync(
                packetWriter,
                sessionKey,
                nameof(ConfigurationPacket).Replace(nameof(Packet), string.Empty),
                CreateConfiguration().ToByteString(),
                true);

            // The parameters written. Column i of every packet holds the samples for parameter i.
            var parameterList = new SampleDataFormat
            {
                ParameterIdentifiers = new ParameterList
                {
                    ParameterIdentifiers =
                    {
                        "Sample.Sine",
                        "Sample.Ramp"
                    }
                }
            };

            // Step 3: collect SamplesPerPacket samples per parameter, then publish them as one packet, until Ctrl+C.
            var sampleIndex = 0;
            var rowSampleIndex = 0;
            try
            {
                while (!exitCts.IsCancellationRequested)
                {
                    // StartTime is the first sample's timestamp, in nanoseconds since the Unix epoch.
                    var startTimeNs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;

                    // Stand-in for real acquisition: wait for the batch window to elapse, then send what was "collected".
                    await Task.Delay(TimeSpan.FromMilliseconds(IntervalNs / 1_000_000 * SamplesPerPacket), exitCts.Token);

                    // Each column holds all of one parameter's samples for this packet, in time order.
                    var sineColumn = new SampleColumn
                    {
                        DoubleSamples = new DoubleSampleList()
                    };
                    var rampColumn = new SampleColumn
                    {
                        DoubleSamples = new DoubleSampleList()
                    };
                    for (var i = 0; i < SamplesPerPacket; i++, sampleIndex++)
                    {
                        sineColumn.DoubleSamples.Samples.Add(CreateSample(Math.Sin(sampleIndex / 10.0)));
                        rampColumn.DoubleSamples.Samples.Add(CreateSample(sampleIndex % 100));
                    }

                    // Column order must match the parameter order in the data format above.
                    var periodicPacket = new PeriodicDataPacket
                    {
                        DataFormat = parameterList,
                        StartTime = startTimeNs,
                        Interval = IntervalNs,
                        Columns =
                        {
                            sineColumn,
                            rampColumn
                        }
                    };

                    // Wrap each serialized payload in a generic packet envelope. The type name tells readers how to parse it.
                    await WriteDataPacketAsync(packetWriter, sessionKey, PeriodicDataPacketType, periodicPacket.ToByteString());

                    // Row and synchro data for separate parameters, covering the same one second window.
                    var rowPacket = CreateRowPacket(startTimeNs, rowSampleIndex);
                    await WriteDataPacketAsync(packetWriter, sessionKey, RowDataPacketType, rowPacket.ToByteString());
                    rowSampleIndex += rowPacket.Timestamps.Count;

                    await WriteDataPacketAsync(packetWriter, sessionKey, SynchroDataPacketType, CreateSynchroPacket(startTimeNs).ToByteString());

                    packetCount++;
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when Ctrl+C is pressed during the delay.
            }
        }
        finally
        {
            // Always runs, even if a write above threw, so the session is never left open.
            try
            {
                // Step 4: end the session so ATLAS and readers are told it is finished.
                var response = await sessionManagementClient.EndSessionAsync(
                    new EndSessionRequest
                    {
                        SessionKey = sessionKey,
                        DataSource = DataSource,
                        TerminationTime = Timestamp.FromDateTime(DateTime.UtcNow)
                    });

                Console.WriteLine(!response.Success ? $"Failed to end session {sessionKey}" : $"Session {sessionKey} ended successfully.");
                Console.WriteLine($"Session {sessionKey} ended after {packetCount} packets.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to end session {sessionKey}: {ex.Message}");
            }

            // Give the in-process server time to publish the last packets to Kafka before it is stopped.
            await Task.Delay(1000, CancellationToken.None);

            // Stops the in-process Stream API server and gRPC channel.
            streamingApiClient.Shutdown();
        }
    }

    // Row data: one row per timestamp, each row holding one sample for every parameter in the data format.
    // This is the opposite layout to periodic data, where a column holds one parameter's samples over time.
    private static RowDataPacket CreateRowPacket(ulong windowStartNs, int firstSampleIndex)
    {
        var packet = new RowDataPacket
        {
            DataFormat = new SampleDataFormat
            {
                ParameterIdentifiers = new ParameterList
                {
                    ParameterIdentifiers =
                    {
                        "Sample.Row.Cosine",
                        "Sample.Row.Square"
                    }
                }
            }
        };

        for (var i = 0; i < RowOffsetsMs.Length; i++)
        {
            // Timestamps are in nanoseconds since the Unix epoch, one per row, in time order.
            packet.Timestamps.Add(windowStartNs + (ulong)RowOffsetsMs[i] * 1_000_000);

            // Sample order within the row must match the parameter order in the data format.
            var n = firstSampleIndex + i;
            packet.Rows.Add(
                new SampleRow
                {
                    DoubleSamples = new DoubleSampleList
                    {
                        Samples =
                        {
                            CreateSample(Math.Cos(n / 3.0)),
                            CreateSample(n % 2 == 0 ? 1.0 : -1.0)
                        }
                    }
                });
        }

        return packet;
    }

    // Synchro data: samples at variable spacing, e.g. one per engine revolution. The first sample is at StartTime
    // and Intervals[k] is the time from sample k to sample k+1, so each column has Intervals.Count + 1 samples.
    private static SynchroDataPacket CreateSynchroPacket(ulong windowStartNs)
    {
        var column = new SampleColumn
        {
            DoubleSamples = new DoubleSampleList()
        };

        // The first sample has no gap before it, so reuse the first gap for its value.
        column.DoubleSamples.Samples.Add(CreateSample(60_000.0 / SynchroIntervalsMs[0]));

        var packet = new SynchroDataPacket
        {
            DataFormat = new SampleDataFormat
            {
                ParameterIdentifiers = new ParameterList
                {
                    ParameterIdentifiers =
                    {
                        "Sample.Synchro.Rpm"
                    }
                }
            },
            StartTime = windowStartNs
        };

        foreach (var intervalMs in SynchroIntervalsMs)
        {
            // Intervals are in nanoseconds.
            packet.Intervals.Add(intervalMs * 1_000_000);

            // RPM is 60 s / time per revolution.
            column.DoubleSamples.Samples.Add(CreateSample(60_000.0 / intervalMs));
        }

        packet.Columns.Add(column);
        return packet;
    }

    // Writes a data packet (not essential) to the data stream only.
    private static async Task WriteDataPacketAsync(
        PacketWriterService.PacketWriterServiceClient packetWriter,
        string sessionKey,
        string type,
        ByteString content)
    {
        await packetWriter.WriteDataPacketAsync(
            new WriteDataPacketRequest
            {
                Detail = new DataPacketDetails
                {
                    DataSource = DataSource,
                    Stream = Stream,
                    SessionKey = sessionKey,
                    Message = new Packet
                    {
                        Content = content,
                        Type = type,
                        IsEssential = false,
                        SessionKey = sessionKey
                    }
                }
            });
    }

    // Declares the parameters written by this sample. ATLAS will not interpret any data without it.
    private static ConfigurationPacket CreateConfiguration()
    {
        return new ConfigurationPacket
        {
            // Must be unique per configuration. A GUID is fine for a sample; production code should use the Key Generator service.
            ConfigId = Guid.NewGuid().ToString("N"),
            ParameterDefinitions =
            {
                new ParameterDefinition
                {
                    Identifier = "Sample.Sine",
                    Name = "Sample Sine",
                    ApplicationName = "SampleWriter",
                    Description = "Sine wave",
                    Units = "unit",
                    DataType = DataType.Float64,
                    FormatString = "%5.2f",
                    MinValue = -1.0,
                    MaxValue = 1.0,
                    Frequencies =
                    {
                        10.0
                    }
                },
                new ParameterDefinition
                {
                    Identifier = "Sample.Ramp",
                    Name = "Sample Ramp",
                    ApplicationName = "SampleWriter",
                    Description = "Ramp from 0 to 99",
                    Units = "unit",
                    DataType = DataType.Float64,
                    FormatString = "%5.0f",
                    MinValue = 0.0,
                    MaxValue = 100.0,
                    Frequencies =
                    {
                        10.0
                    }
                },

                // Row data parameters: must be flagged as accepting row data, and have no fixed frequency.
                new ParameterDefinition
                {
                    Identifier = "Sample.Row.Cosine",
                    Name = "Sample Row Cosine",
                    ApplicationName = "SampleWriter",
                    Description = "Cosine wave sent as timestamped rows",
                    Units = "unit",
                    DataType = DataType.Float64,
                    FormatString = "%5.2f",
                    MinValue = -1.0,
                    MaxValue = 1.0,
                    IncludesRowData = true
                },
                new ParameterDefinition
                {
                    Identifier = "Sample.Row.Square",
                    Name = "Sample Row Square",
                    ApplicationName = "SampleWriter",
                    Description = "Square wave sent as timestamped rows",
                    Units = "unit",
                    DataType = DataType.Float64,
                    FormatString = "%5.0f",
                    MinValue = -1.0,
                    MaxValue = 1.0,
                    IncludesRowData = true
                },

                // Synchro data parameter: must be flagged as accepting synchro data.
                new ParameterDefinition
                {
                    Identifier = "Sample.Synchro.Rpm",
                    Name = "Sample Synchro RPM",
                    ApplicationName = "SampleWriter",
                    Description = "RPM sampled once per revolution at a variable rate",
                    Units = "RPM",
                    DataType = DataType.Float64,
                    FormatString = "%5.0f",
                    MinValue = 0.0,
                    MaxValue = 1000.0,
                    IncludesSynchroData = true
                }
            },

            // Exactly one group: several groups in one configuration silently produce zero parameters.
            GroupDefinitions =
            {
                new GroupDefinition
                {
                    Identifier = "SampleWriter",
                    ApplicationName = "SampleWriter",
                    Name = "Sample Writer",
                    Description = "Parameters written by the sample writer"
                }
            }
        };
    }

    // Session packets (new session, configuration, end of session) must go to both the data stream and the main
    // stream (""); ATLAS discovers sessions from the main stream and reads configuration from each stream.
    private static async Task WritePacketToBothStreamsAsync(
        PacketWriterService.PacketWriterServiceClient packetWriter,
        string sessionKey,
        string type,
        ByteString content,
        bool isEssential)
    {
        foreach (var stream in new[]
                 {
                     Stream, string.Empty
                 })
        {
            await packetWriter.WriteDataPacketAsync(
                new WriteDataPacketRequest
                {
                    Detail = new DataPacketDetails
                    {
                        DataSource = DataSource,
                        Stream = stream,
                        SessionKey = sessionKey,
                        Message = new Packet
                        {
                            Content = content,
                            Type = type,
                            IsEssential = isEssential,
                            SessionKey = sessionKey
                        }
                    }
                });
        }
    }

    // Builds a valid double sample.
    private static DoubleSample CreateSample(double value)
    {
        return new DoubleSample
        {
            Value = value,
            Status = DataStatus.Valid
        };
    }
}