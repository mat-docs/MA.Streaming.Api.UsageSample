<img src="/images/malogo.png" width="300" align="right" /><br><br><br>

# Stream API Sample Code
Collection of example code and best practices to use the Stream API.

Stream API is a standard API to expose streaming data from SECU units and abstract away proprietary implementation details. Consumers of this API will be able to write software that interfaces with any viewer, network protocol, or storage technology of their choice. All the data from the SECU unit (after RDA filtering) will be available on the stream. This will be integrated with a protocol for streaming engineering (calibrated) telemetry, interoperating with ATLAS clients and the surrounding data processing ecosystem.

Stream API is responsible for publishing and consuming data from the Kafka broker. Created under the gRPC framework, it allows clients to communicate to a server which handles the Kafka communication. 

It is language and platform agnostic. However, Nuget packages for the C# implementation is provided to registered users in the [Motion Applied Nuget Repository](https://github.com/mat-docs/packages). Proto files are provided in the form of Nuget packages as part of the [Motion Applied Nuget Repository](https://github.com/mat-docs/packages).

See the [API Documentation](https://atlas.motionapplied.com/secu4/open_streaming_architecture/stream_api/) for more details.

## Samples

| Sample | Language | Description |
| --- | --- | --- |
| [`C#/MA.Streaming.SampleWriter`](C%23/MA.Streaming.SampleWriter) | C# | Creates a session and writes periodic, row and synchro data, plus the session metadata ATLAS needs. |
| [`C#/MA.Streaming.SampleReader`](C%23/MA.Streaming.SampleReader) | C# | Watches a data source for live sessions and prints every sample it receives. |
| [`Python`](Python/README.md) | Python | Basic writer, basic reader and an SQLRace reader. These need a Stream API server, see [docs/python.md](docs/python.md). |

The two C# samples are in `C#/MA.Streaming.Api.UsageSample.sln`. Full C# documentation is in [docs/csharp.md](docs/csharp.md).

### Prerequisites

- .NET 8.0 SDK or later
- A Kafka broker on `localhost:9094`. [docs/csharp.md](docs/csharp.md#docker-setup) has a Docker Compose file that starts one.

That is all you need. Both samples use the Local client (`MA.Streaming.Proto.Client.Local`), which runs the Stream API inside the app, so there is no separate Stream API server to start. A server is only needed if your own app uses the Remote client (`MA.Streaming.Proto.Client.Remote`). If you do run the Docker Stream API server on port 13579, it will clash with the writer sample; stop it or change the writer's `streamApiPort`.

### Running the samples

Start the reader first, then the writer, each in its own terminal:

```powershell
dotnet run --project "C#/MA.Streaming.SampleReader"
```

```powershell
dotnet run --project "C#/MA.Streaming.SampleWriter"
```

The writer creates a session on the `Default` data source and writes one second of data every second. The reader is notified of the new session and prints each sample as `[timestamp] parameter: value`. Press Ctrl+C in either app to stop it. The writer ends its session on exit, which the reader reports as a session stop.

### What the writer sends

| Packet | Parameters | Layout |
| --- | --- | --- |
| Periodic data | `Sample.Sine`, `Sample.Ramp` | One column per parameter holding evenly spaced samples (10 Hz). |
| Row data | `Sample.Row.Cosine`, `Sample.Row.Square` | One row per timestamp, each holding one sample for every parameter. Rows can be irregularly spaced. |
| Synchro data | `Sample.Synchro.Rpm` | One column of samples with a variable gap between each sample, like one sample per engine revolution. |

Before any data, the writer sends a `ConfigurationPacket` declaring these parameters so ATLAS can interpret them. Session packets go to both the data stream (`SampleStream`) and the main stream (`""`), as ATLAS requires.

### Running both samples together

Each Local client starts its own gRPC server, so two apps on one machine need different ports. The writer uses the default port, 13579, and the reader uses 13580 (set with `streamApiPort` in its `StreamingApiConfiguration`).
