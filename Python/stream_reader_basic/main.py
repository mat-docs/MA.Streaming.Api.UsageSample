"""Basic example to read live data from the Stream API.

This example finds a live session on a data source, or waits for one to start, and
prints every periodic, row and synchro data sample it receives. Press Ctrl+C to exit.

Connects to a Stream API server on localhost:13579, see `stream_api.py`.

See Also:
    stream_writer_basic
"""

import logging
import threading
import time

from ma.streaming.api.v1 import api_pb2
from session_notifier import SessionNotifier
from session_reader import SessionReader
from stream_api import StreamApi

logging.basicConfig(level=logging.INFO)
logger = logging.getLogger(__name__)

DATA_SOURCE = "Default"


class SampleReader:
    """Starts a reader for each live session and stops it when the session ends."""

    def __init__(self, stream_api: StreamApi):
        self.stream_api = stream_api
        self.notifier = SessionNotifier(stream_api, self.on_session_started, self.on_session_ended)
        # Running readers keyed by session key. Notifications arrive on other threads.
        self.readers = {}
        self.lock = threading.Lock()

    def start(self):
        """Subscribe to session notifications, then attach to a session that is already live."""
        # Subscribe first so a session that starts while we look is not missed.
        self.notifier.subscribe(DATA_SOURCE)

        session_key = self.find_live_session()
        if session_key:
            logger.info("Found an active session with key: %s. Starting to read data from it...", session_key)
            self.on_session_started(session_key, DATA_SOURCE)
        else:
            logger.info("No active sessions found. Waiting for new sessions.")

    def stop(self):
        """Stop listening for sessions and stop every reader."""
        self.notifier.unsubscribe()
        with self.lock:
            readers = list(self.readers.values())
            self.readers.clear()
        for reader in readers:
            reader.stop()
        for reader in readers:
            reader.join()

    def find_live_session(self):
        """Return the most recent session that is not yet complete, or None."""
        session_stub = self.stream_api.session_management_service_stub
        current_sessions = session_stub.GetCurrentSessions(api_pb2.GetCurrentSessionsRequest(data_source=DATA_SOURCE))
        for session_key in reversed(current_sessions.session_keys):
            session_info = session_stub.GetSessionInfo(api_pb2.GetSessionInfoRequest(session_key=session_key))
            if not session_info.is_complete:
                return session_key
        return None

    def on_session_started(self, session_key: str, data_source: str):
        """Start reading a new live session in the background."""
        with self.lock:
            if session_key in self.readers:
                return
            logger.info("New session started with key: %s for data source: %s", session_key, data_source)
            reader = SessionReader(self.stream_api, session_key, data_source)
            self.readers[session_key] = reader
        reader.start()

    def on_session_ended(self, session_key: str, data_source: str):
        """Stop reading a session that has ended. Other sessions are not affected."""
        logger.info("Session stopped with key: %s for data source: %s", session_key, data_source)
        with self.lock:
            reader = self.readers.pop(session_key, None)
        if reader is not None:
            reader.stop()


def main():
    stream_api = StreamApi()
    sample_reader = SampleReader(stream_api)
    sample_reader.start()
    try:
        # Block until the user presses Ctrl+C.
        while True:
            time.sleep(1)
    except KeyboardInterrupt:
        pass
    finally:
        sample_reader.stop()


if __name__ == "__main__":
    main()
