"""Turn the Stream API's session notification streams into plain callbacks."""

import logging
import threading
from typing import Callable

import grpc

from ma.streaming.api.v1 import api_pb2
from stream_api import StreamApi

logger = logging.getLogger(__name__)

# Called with the session key and the data source.
SessionCallback = Callable[[str, str], None]


class SessionNotifier:
    """Listens for session start and stop notifications on one data source."""

    def __init__(
        self,
        stream_api: StreamApi,
        on_session_started: SessionCallback,
        on_session_ended: SessionCallback,
    ):
        self.stream_api = stream_api
        self.on_session_started = on_session_started
        self.on_session_ended = on_session_ended
        self._calls = []
        self._threads = []

    def subscribe(self, data_source: str):
        """Start listening for session start and stop notifications on the data source."""
        session_stub = self.stream_api.session_management_service_stub

        # Open the two server-streaming calls (start and stop notifications).
        start_call = session_stub.GetSessionStartNotification(
            api_pb2.GetSessionStartNotificationRequest(data_source=data_source)
        )
        stop_call = session_stub.GetSessionStopNotification(
            api_pb2.GetSessionStopNotificationRequest(data_source=data_source)
        )
        self._calls = [start_call, stop_call]

        # Read each stream on its own background thread.
        for call, callback in ((start_call, self.on_session_started), (stop_call, self.on_session_ended)):
            thread = threading.Thread(target=self._read, args=(call, callback), daemon=True)
            thread.start()
            self._threads.append(thread)

    def unsubscribe(self):
        """Stop listening and wait for the reader threads to finish."""
        for call in self._calls:
            call.cancel()
        for thread in self._threads:
            thread.join()
        self._calls = []
        self._threads = []

    @staticmethod
    def _read(call, callback: SessionCallback):
        try:
            for notification in call:
                callback(notification.session_key, notification.data_source)
        except grpc.RpcError as error:
            # Cancelling the call, which is how we unsubscribe, raises CANCELLED.
            if error.code() != grpc.StatusCode.CANCELLED:
                logger.error("Session notification stream failed: %s", error)
