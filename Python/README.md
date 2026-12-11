# Stream API Python Example
## Compiling from proto files

Python definitions can be generated from the proto files. 

The latest proto file can be found on [GitHub](https://github.com/Software-Products/MA.DataPlatforms.Protocol).

Python’s gRPC tools include the protocol buffer compiler protoc and the special plugin for generating server and client 
code from .proto service definitions.

```commandline
python -m pip install grpcio-tools
```
A batch script has been included to make this process easier. 
To compile the required Python definitions, clone the repo and update the `path_to_proto` parameter in `gen_proto.bat`.

Run the script at the project root and make sure that the root path is included in the Python path at runtime.

```commandline
gen_proto.bat
```

## Stream Writer Basic

This example demonstrates how to publish new data via the Stream API.

Two parameters are present as part of this sample, `Sin:MyApp`, and `Cos:MyApp`,corresponding
to a sine and cosine wave.

## Stream Reader SQLRace

This example demonstrates how to consume data from the broker via the Stream API.
The example will read packets for an ongoing session, and write the contents to an
ATLAS Session.
If there are no ongoing session, it will wait until a new one starts.

## Stream Reader Basic

This example demonstrates how to consume live data via the Stream API without needing ATLAS.
It is the Python equivalent of the C# `MA.Streaming.SampleReader`.

It finds a live session on the `Default` data source, or waits for one to start, and prints every
periodic, row and synchro data sample as `[timestamp] parameter: value`. Press Ctrl+C to exit.

Like the other Python examples it connects to a Stream API server on `localhost:13579`, so the
`stream-api-server` container needs to be running. Run it from the project root, which must be on
the Python path:

```commandline
set PYTHONPATH=.
python stream_reader_basic/main.py
```

The code is split into `session_notifier.py` (session start and stop notifications),
`session_reader.py` (reading and decoding the packets of one session) and `main.py`
(starts a reader for each live session and stops it when the session ends).
