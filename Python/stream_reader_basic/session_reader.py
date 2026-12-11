"""Read the packets of a single session and print each data sample."""

import logging
import threading
from datetime import datetime, timedelta, timezone
from typing import Iterator, List, Tuple

import grpc

from ma.streaming.api.v1 import api_pb2
from ma.streaming.open_data.v1 import open_data_pb2
from stream_api import StreamApi

logger = logging.getLogger(__name__)

UNIX_EPOCH = datetime(1970, 1, 1, tzinfo=timezone.utc)

# Packet type names used to pick out each kind of data.
PERIODIC_DATA = "PeriodicData"
ROW_DATA = "RowData"
SYNCHRO_DATA = "SynchroData"

# A decoded sample: timestamp in nanoseconds since the Unix epoch, parameter, value.
Sample = Tuple[int, str, float]


def to_datetime(timestamp_ns: int) -> datetime:
    """Convert nanoseconds since the Unix epoch to a datetime."""
    return UNIX_EPOCH + timedelta(microseconds=timestamp_ns // 1000)


def column_values(column: open_data_pb2.SampleColumn) -> List[float]:
    """Get the sample values of a column, whichever type of sample it holds."""
    return [sample.value for sample in getattr(column, column.WhichOneof("list")).samples]


def periodic_samples(packet: open_data_pb2.PeriodicDataPacket, parameters: List[str]) -> Iterator[Sample]:
    """Periodic data: column i holds the samples for parameter i, evenly spaced in time."""
    for parameter, column in zip(parameters, packet.columns):
        for index, value in enumerate(column_values(column)):
            # Samples are evenly spaced: timestamp = start + interval * index (nanoseconds).
            yield packet.start_time + packet.interval * index, parameter, value


def row_samples(packet: open_data_pb2.RowDataPacket, parameters: List[str]) -> Iterator[Sample]:
    """Row data: each row has its own timestamp and holds one sample for every parameter.

    The nesting is the reverse of periodic data.
    """
    for timestamp, row in zip(packet.timestamps, packet.rows):
        # Sample i in the row belongs to parameter i.
        for parameter, sample in zip(parameters, getattr(row, row.WhichOneof("list")).samples):
            yield timestamp, parameter, sample.value


def synchro_samples(packet: open_data_pb2.SynchroDataPacket, parameters: List[str]) -> Iterator[Sample]:
    """Synchro data: one column per parameter, but the spacing between samples varies.

    The first sample is at `start_time` and each interval is the time since the previous
    sample, so each column has one more sample than there are intervals.
    """
    for parameter, column in zip(parameters, packet.columns):
        timestamp = packet.start_time
        for index, value in enumerate(column_values(column)):
            if index > 0:
                timestamp += packet.intervals[index - 1]
            yield timestamp, parameter, value


class SessionReader:
    """Reads the packets of one session on a background thread until it is stopped."""

    def __init__(self, stream_api: StreamApi, session_key: str, data_source: str):
        self.stream_api = stream_api
        self.session_key = session_key
        self.data_source = data_source
        self._call = None
        self._stopped = threading.Event()
        self._thread = threading.Thread(target=self._run, name=f"reader-{session_key}", daemon=True)
        # Parameter lists looked up by data format identifier, so each is only fetched once.
        self._parameter_lists = {}

    def start(self):
        """Start reading on a background thread."""
        self._thread.start()

    def stop(self):
        """Stop reading. Safe to call more than once, and from any thread."""
        self._stopped.set()
        if self._call is not None:
            self._call.cancel()

    def join(self):
        """Wait for the reading thread to finish."""
        self._thread.join()

    def _run(self):
        connection = None
        try:
            connection = self._connect()
            # Open a server-streaming call that delivers batches of packets.
            self._call = self.stream_api.packet_reader_service_stub.ReadPackets(
                api_pb2.ReadPacketsRequest(connection=connection)
            )
            if self._stopped.is_set():
                self._call.cancel()

            for packets_response in self._call:
                for packet_response in packets_response.response:
                    self._handle_packet(packet_response.packet)
        except grpc.RpcError as error:
            # Cancelling the call, which is how we stop, raises CANCELLED.
            if error.code() != grpc.StatusCode.CANCELLED:
                logger.error("Reading session %s failed: %s", self.session_key, error)
        finally:
            if connection is not None:
                self._close(connection)

    def _connect(self):
        """Create a connection starting from the session's current offsets."""
        session_info = self.stream_api.session_management_service_stub.GetSessionInfo(
            api_pb2.GetSessionInfoRequest(session_key=self.session_key)
        )

        # The offset of each stream is keyed by "<data source>.<stream>:<partition>".
        stream_offsets = [
            session_info.topic_partition_offsets.get(f"{self.data_source}.{stream}:0", 0)
            for stream in session_info.streams
        ]
        response = self.stream_api.connection_manager_service_stub.NewConnection(
            api_pb2.NewConnectionRequest(
                details=api_pb2.ConnectionDetails(
                    data_source=self.data_source,
                    session_key=self.session_key,
                    main_offset=session_info.main_offset,
                    essentials_offset=session_info.essentials_offset,
                    streams=session_info.streams,
                    stream_offsets=stream_offsets,
                )
            )
        )
        return response.connection

    def _close(self, connection):
        try:
            self.stream_api.connection_manager_service_stub.CloseConnection(
                api_pb2.CloseConnectionRequest(connection=connection)
            )
        except grpc.RpcError as error:
            logger.warning("Could not close connection: %s", error)

    def _handle_packet(self, packet: open_data_pb2.Packet):
        # Packets are generic envelopes; the type name says how to parse the payload.
        # Anything that isn't periodic, row or synchro data is skipped.
        if packet.type == PERIODIC_DATA:
            data = open_data_pb2.PeriodicDataPacket.FromString(packet.content)
            samples = periodic_samples
        elif packet.type == ROW_DATA:
            data = open_data_pb2.RowDataPacket.FromString(packet.content)
            samples = row_samples
        elif packet.type == SYNCHRO_DATA:
            data = open_data_pb2.SynchroDataPacket.FromString(packet.content)
            samples = synchro_samples
        else:
            return

        parameters = self._get_parameters(data.data_format)
        if parameters is None:
            return
        for timestamp, parameter, value in samples(data, parameters):
            print(f"[{to_datetime(timestamp)}] {parameter}: {value}")

    def _get_parameters(self, data_format: open_data_pb2.SampleDataFormat):
        """Work out which parameters a packet's samples belong to.

        A packet either carries the list inline or references a data format whose list
        must be looked up. Returns None if neither is present.
        """
        which = data_format.WhichOneof("format")
        if which == "parameter_identifiers":
            return list(data_format.parameter_identifiers.parameter_identifiers)
        if which == "data_format_identifier":
            identifier = data_format.data_format_identifier
            if identifier not in self._parameter_lists:
                response = self.stream_api.data_format_manager_service_stub.GetParametersList(
                    api_pb2.GetParametersListRequest(
                        data_source=self.data_source, data_format_identifier=identifier
                    )
                )
                self._parameter_lists[identifier] = list(response.parameters)
            return self._parameter_lists[identifier]
        # No format information, so the samples can't be mapped to parameters.
        return None
