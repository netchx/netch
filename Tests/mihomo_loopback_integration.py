#!/usr/bin/env python3
"""Loopback-only integration tests for a single Mihomo process."""

from __future__ import annotations

import contextlib
import ipaddress
import select
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from pathlib import Path


LOOPBACK_HOST = "127.0.0.1"
UDP_SOURCE_A = "127.1.11.1"
UDP_SOURCE_B = "127.1.11.2"
MIHOMO_CANDIDATES = (
    Path("Other") / "release" / "mihomo.exe",
    Path("release") / "bin" / "mihomo.exe",
)


def require_loopback_ipv4(host: str) -> None:
    try:
        address = ipaddress.IPv4Address(host)
    except ipaddress.AddressValueError as exc:
        raise ValueError(f"expected an IPv4 literal, got {host!r}") from exc
    if not address.is_loopback:
        raise ValueError(f"refusing non-loopback address {host!r}")


def recv_exact(sock: socket.socket, size: int) -> bytes:
    chunks: list[bytes] = []
    received = 0
    while received < size:
        chunk = sock.recv(size - received)
        if not chunk:
            raise EOFError(f"socket closed after {received} of {size} bytes")
        chunks.append(chunk)
        received += len(chunk)
    return b"".join(chunks)


def encode_ipv4_port(host: str, port: int) -> bytes:
    require_loopback_ipv4(host)
    return b"\x01" + socket.inet_aton(host) + struct.pack("!H", port)


def read_tcp_socks_address(sock: socket.socket, address_type: int) -> tuple[str, int]:
    if address_type == 1:
        host = socket.inet_ntoa(recv_exact(sock, 4))
    elif address_type == 3:
        length = recv_exact(sock, 1)[0]
        host = recv_exact(sock, length).decode("ascii")
    elif address_type == 4:
        host = socket.inet_ntop(socket.AF_INET6, recv_exact(sock, 16))
    else:
        raise ValueError(f"unsupported SOCKS5 address type {address_type}")
    port = struct.unpack("!H", recv_exact(sock, 2))[0]
    return host, port


def read_socks_reply(sock: socket.socket) -> tuple[int, str, int]:
    version, reply, reserved, address_type = recv_exact(sock, 4)
    if version != 5 or reserved != 0:
        raise ValueError(f"invalid SOCKS5 reply header {bytes([version, reply, reserved, address_type])!r}")
    host, port = read_tcp_socks_address(sock, address_type)
    return reply, host, port


def encode_socks_reply(reply: int, host: str = "0.0.0.0", port: int = 0) -> bytes:
    if host == "0.0.0.0":
        address = b"\x01\x00\x00\x00\x00"
    else:
        require_loopback_ipv4(host)
        address = b"\x01" + socket.inet_aton(host)
    return b"\x05" + bytes([reply, 0]) + address + struct.pack("!H", port)


def decode_udp_packet(packet: bytes) -> tuple[str, int, bytes]:
    if len(packet) < 4:
        raise ValueError("SOCKS5 UDP datagram is shorter than its header")
    if packet[0:2] != b"\x00\x00" or packet[2] != 0:
        raise ValueError("SOCKS5 UDP fragmentation or reserved bits are unsupported")
    address_type = packet[3]
    offset = 4
    if address_type == 1:
        end = offset + 4
        if len(packet) < end:
            raise ValueError("truncated IPv4 UDP address")
        host = socket.inet_ntoa(packet[offset:end])
        offset = end
    elif address_type == 3:
        if len(packet) < offset + 1:
            raise ValueError("truncated domain UDP address length")
        length = packet[offset]
        offset += 1
        end = offset + length
        if len(packet) < end:
            raise ValueError("truncated domain UDP address")
        host = packet[offset:end].decode("ascii")
        offset = end
    elif address_type == 4:
        end = offset + 16
        if len(packet) < end:
            raise ValueError("truncated IPv6 UDP address")
        host = socket.inet_ntop(socket.AF_INET6, packet[offset:end])
        offset = end
    else:
        raise ValueError(f"unsupported UDP address type {address_type}")
    if len(packet) < offset + 2:
        raise ValueError("truncated UDP port")
    port = struct.unpack("!H", packet[offset : offset + 2])[0]
    return host, port, packet[offset + 2 :]


def encode_udp_packet(host: str, port: int, payload: bytes) -> bytes:
    return b"\x00\x00\x00" + encode_ipv4_port(host, port) + payload


@dataclass(frozen=True)
class ProxyEvent:
    kind: str
    target_host: str
    target_port: int
    payload: bytes | None = None


class _AcceptServer:
    def __init__(self) -> None:
        self.host = LOOPBACK_HOST
        self._listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self._listener.bind((self.host, 0))
        self._listener.listen(64)
        self._listener.settimeout(0.2)
        self.port = self._listener.getsockname()[1]
        self._stop = threading.Event()
        self._lock = threading.Lock()
        self._sockets: set[socket.socket] = set()
        self._workers: list[threading.Thread] = []
        self._accept_thread = threading.Thread(target=self._accept_loop, daemon=True)
        self._accept_thread.start()

    def _accept_loop(self) -> None:
        while not self._stop.is_set():
            try:
                conn, peer = self._listener.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            if not ipaddress.IPv4Address(peer[0]).is_loopback:
                conn.close()
                continue
            conn.settimeout(0.2)
            with self._lock:
                self._sockets.add(conn)
            worker = threading.Thread(target=self._run_client, args=(conn,), daemon=True)
            with self._lock:
                self._workers.append(worker)
            worker.start()

    def _run_client(self, conn: socket.socket) -> None:
        try:
            self._handle_client(conn)
        except (EOFError, OSError, ValueError, ConnectionError, socket.timeout):
            pass
        finally:
            with self._lock:
                self._sockets.discard(conn)
            try:
                conn.close()
            except OSError:
                pass

    def _track_socket(self, sock: socket.socket) -> None:
        with self._lock:
            self._sockets.add(sock)

    def _untrack_socket(self, sock: socket.socket) -> None:
        with self._lock:
            self._sockets.discard(sock)

    def _handle_client(self, conn: socket.socket) -> None:
        raise NotImplementedError

    def close(self) -> None:
        self._stop.set()
        try:
            self._listener.close()
        except OSError:
            pass
        with self._lock:
            sockets = list(self._sockets)
            workers = list(self._workers)
        for sock in sockets:
            try:
                sock.close()
            except OSError:
                pass
        self._accept_thread.join(timeout=1.5)
        for worker in workers:
            worker.join(timeout=1.5)


class TcpEchoServer(_AcceptServer):
    def __init__(self, label: str) -> None:
        self.label = label
        self.prefix = f"TCP[{label}] ".encode("ascii")
        super().__init__()

    def response_for(self, payload: bytes) -> bytes:
        return self.prefix + payload

    def _handle_client(self, conn: socket.socket) -> None:
        buffer = bytearray()
        while not self._stop.is_set() and b"\n" not in buffer and len(buffer) < 65536:
            try:
                chunk = conn.recv(4096)
            except socket.timeout:
                continue
            if not chunk:
                return
            buffer.extend(chunk)
        if buffer:
            conn.sendall(self.prefix + bytes(buffer))


class UdpEchoServer:
    def __init__(self, label: str) -> None:
        self.label = label
        self.prefix = f"UDP[{label}] ".encode("ascii")
        self.host = LOOPBACK_HOST
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._sock.bind((self.host, 0))
        self._sock.settimeout(0.2)
        self.port = self._sock.getsockname()[1]
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()

    def response_for(self, payload: bytes) -> bytes:
        return self.prefix + payload

    def _run(self) -> None:
        while not self._stop.is_set():
            try:
                payload, peer = self._sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError:
                break
            if not ipaddress.IPv4Address(peer[0]).is_loopback:
                continue
            try:
                self._sock.sendto(self.prefix + payload, peer)
            except OSError:
                pass

    def close(self) -> None:
        self._stop.set()
        try:
            self._sock.close()
        except OSError:
            pass
        self._thread.join(timeout=1.5)


class MockSocks5Server(_AcceptServer):
    def __init__(self, label: str) -> None:
        self.label = label
        self._events: list[ProxyEvent] = []
        super().__init__()

    def mark(self) -> int:
        with self._lock:
            return len(self._events)

    def events_since(self, mark: int) -> list[ProxyEvent]:
        with self._lock:
            return list(self._events[mark:])

    def _record(self, kind: str, host: str, port: int, payload: bytes | None = None) -> None:
        with self._lock:
            self._events.append(ProxyEvent(kind, host, port, payload))

    def _handle_client(self, conn: socket.socket) -> None:
        version, method_count = recv_exact(conn, 2)
        if version != 5:
            return
        methods = recv_exact(conn, method_count)
        if 0 not in methods:
            conn.sendall(b"\x05\xff")
            return
        conn.sendall(b"\x05\x00")
        version, command, reserved, address_type = recv_exact(conn, 4)
        if version != 5 or reserved != 0:
            conn.sendall(encode_socks_reply(0x01))
            return
        host, port = read_tcp_socks_address(conn, address_type)
        if command == 1:
            self._serve_connect(conn, host, port)
        elif command == 3:
            self._serve_udp_associate(conn)
        else:
            conn.sendall(encode_socks_reply(0x07))

    def _serve_connect(self, conn: socket.socket, host: str, port: int) -> None:
        try:
            require_loopback_ipv4(host)
        except ValueError:
            conn.sendall(encode_socks_reply(0x02))
            return
        self._record("tcp", host, port)
        try:
            upstream = socket.create_connection((host, port), timeout=5.0)
        except OSError:
            conn.sendall(encode_socks_reply(0x05))
            return
        upstream.settimeout(0.2)
        try:
            bound_host, bound_port = upstream.getsockname()[:2]
            conn.sendall(encode_socks_reply(0, bound_host, bound_port))
            self._relay_tcp(conn, upstream)
        finally:
            upstream.close()

    def _relay_tcp(self, client: socket.socket, upstream: socket.socket) -> None:
        while not self._stop.is_set():
            try:
                readable, _, _ = select.select([client, upstream], [], [], 0.2)
            except (OSError, ValueError):
                return
            for source in readable:
                try:
                    data = source.recv(65536)
                except socket.timeout:
                    continue
                except OSError:
                    return
                if not data:
                    return
                destination = upstream if source is client else client
                try:
                    destination.sendall(data)
                except (OSError, socket.timeout):
                    return

    def _serve_udp_associate(self, conn: socket.socket) -> None:
        relay = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        relay.bind((self.host, 0))
        relay.settimeout(0.2)
        self._track_socket(relay)
        try:
            relay_host, relay_port = relay.getsockname()
            conn.sendall(encode_socks_reply(0, relay_host, relay_port))
            while not self._stop.is_set():
                try:
                    readable, _, _ = select.select([conn, relay], [], [], 0.2)
                except (OSError, ValueError):
                    return
                if conn in readable:
                    try:
                        data = conn.recv(1024)
                    except socket.timeout:
                        data = b""
                    except OSError:
                        return
                    if not data:
                        return
                if relay not in readable:
                    continue
                try:
                    packet, client_address = relay.recvfrom(65535)
                except socket.timeout:
                    continue
                except OSError:
                    return
                if not ipaddress.IPv4Address(client_address[0]).is_loopback:
                    continue
                try:
                    target_host, target_port, payload = decode_udp_packet(packet)
                    require_loopback_ipv4(target_host)
                except (UnicodeDecodeError, ValueError):
                    continue
                self._record("udp", target_host, target_port, payload)
                try:
                    reply = self._udp_roundtrip((target_host, target_port), payload)
                except (OSError, TimeoutError):
                    continue
                try:
                    relay.sendto(
                        encode_udp_packet(target_host, target_port, reply),
                        client_address,
                    )
                except OSError:
                    return
        finally:
            self._untrack_socket(relay)
            relay.close()

    def _udp_roundtrip(self, target: tuple[str, int], payload: bytes) -> bytes:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as upstream:
            upstream.bind((self.host, 0))
            upstream.settimeout(0.2)
            upstream.sendto(payload, target)
            deadline = time.monotonic() + 5.0
            while not self._stop.is_set() and time.monotonic() < deadline:
                try:
                    reply, sender = upstream.recvfrom(65535)
                except socket.timeout:
                    continue
                if sender != target:
                    continue
                return reply
        raise TimeoutError(f"no UDP reply from {target[0]}:{target[1]}")


class Socks5ClientSession:
    def __init__(self, proxy_port: int, source_ip: str = LOOPBACK_HOST) -> None:
        require_loopback_ipv4(LOOPBACK_HOST)
        require_loopback_ipv4(source_ip)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.settimeout(5.0)
        self.sock.bind((source_ip, 0))
        self.sock.connect((LOOPBACK_HOST, proxy_port))
        self.sock.sendall(b"\x05\x01\x00")
        reply = recv_exact(self.sock, 2)
        if reply != b"\x05\x00":
            raise AssertionError(f"SOCKS5 negotiation failed: {reply.hex()}")

    def send_request(self, command: int, host: str, port: int) -> tuple[int, str, int]:
        request = b"\x05" + bytes([command, 0]) + encode_ipv4_port(host, port)
        self.sock.sendall(request)
        return read_socks_reply(self.sock)

    def close(self) -> None:
        try:
            self.sock.close()
        except OSError:
            pass


def tcp_request_via_socks(
    proxy_port: int,
    target_host: str,
    target_port: int,
    payload: bytes,
    source_ip: str = LOOPBACK_HOST,
) -> bytes:
    require_loopback_ipv4(target_host)
    session = Socks5ClientSession(proxy_port, source_ip)
    try:
        reply, reply_host, reply_port = session.send_request(1, target_host, target_port)
        if reply != 0:
            raise AssertionError(
                f"SOCKS5 CONNECT failed with reply {reply} from {reply_host}:{reply_port}"
            )
        session.sock.sendall(payload)
        chunks: list[bytes] = []
        while True:
            try:
                chunk = session.sock.recv(65536)
            except socket.timeout:
                break
            if not chunk:
                break
            chunks.append(chunk)
        return b"".join(chunks)
    finally:
        session.close()


class Socks5UdpAssociation:
    def __init__(
        self,
        proxy_port: int,
        source_ip: str,
        udp_sock: socket.socket,
        client_endpoint: tuple[str, int],
    ) -> None:
        require_loopback_ipv4(source_ip)
        self.source_ip = source_ip
        self.udp_sock = udp_sock
        self.udp_sock.settimeout(5.0)
        self.control: Socks5ClientSession | None = None
        self.relay: tuple[str, int] = (LOOPBACK_HOST, 0)
        try:
            self.control = Socks5ClientSession(proxy_port, source_ip)
            reply, relay_host, relay_port = self.control.send_request(
                3, client_endpoint[0], client_endpoint[1]
            )
            if reply != 0:
                raise AssertionError(
                    f"SOCKS5 UDP ASSOCIATE failed with reply {reply} from {relay_host}:{relay_port}"
                )
            if relay_host == "0.0.0.0":
                relay_host = LOOPBACK_HOST
            require_loopback_ipv4(relay_host)
            if relay_port == 0:
                raise AssertionError("SOCKS5 UDP ASSOCIATE returned port 0")
            self.relay = (relay_host, relay_port)
        except BaseException:
            self.close()
            raise

    def send(self, target_host: str, target_port: int, payload: bytes) -> None:
        self.udp_sock.sendto(
            encode_udp_packet(target_host, target_port, payload),
            self.relay,
        )

    def receive(self, timeout: float = 5.0) -> tuple[str, int, bytes, tuple[str, int]]:
        self.udp_sock.settimeout(timeout)
        packet, peer = self.udp_sock.recvfrom(65535)
        host, port, payload = decode_udp_packet(packet)
        return host, port, payload, peer

    def close(self) -> None:
        if self.control is not None:
            self.control.close()
        try:
            self.udp_sock.close()
        except OSError:
            pass


def udp_request_via_socks(
    proxy_port: int,
    target_host: str,
    target_port: int,
    payload: bytes,
) -> tuple[bytes, tuple[str, int]]:
    udp_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    udp_sock.bind((LOOPBACK_HOST, 0))
    source_endpoint = udp_sock.getsockname()[:2]
    association = Socks5UdpAssociation(
        proxy_port,
        LOOPBACK_HOST,
        udp_sock,
        source_endpoint,
    )
    try:
        association.send(target_host, target_port, payload)
        reply_host, reply_port, reply_payload, peer = association.receive()
        if (reply_host, reply_port) != (target_host, target_port):
            raise AssertionError(
                f"unexpected UDP reply address {reply_host}:{reply_port}"
            )
        if peer != association.relay:
            raise AssertionError(
                f"UDP reply peer {peer} does not match relay {association.relay}"
            )
        return reply_payload, peer
    finally:
        association.close()


def allocate_shared_tcp_udp_port(used_ports: set[int]) -> int:
    for _ in range(200):
        tcp = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            tcp.bind((LOOPBACK_HOST, 0))
            port = tcp.getsockname()[1]
            if port in used_ports:
                continue
            udp.bind((LOOPBACK_HOST, port))
            used_ports.add(port)
            return port
        except OSError:
            continue
        finally:
            tcp.close()
            udp.close()
    raise RuntimeError("could not allocate a free TCP/UDP loopback port")


class MihomoProcess:
    def __init__(self, binary: Path, workdir: Path) -> None:
        self.binary = binary
        self.workdir = workdir
        self.config_path = workdir / "config.yaml"
        self.log_path = workdir / "mihomo.log"
        self._log_handle = None
        self._process: subprocess.Popen[bytes] | None = None
        self._log_data = b""

    def validate(self) -> None:
        result = subprocess.run(
            [
                str(self.binary),
                "-t",
                "-d",
                str(self.workdir),
                "-f",
                str(self.config_path),
            ],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            timeout=15,
            check=False,
        )
        if result.returncode != 0:
            output = result.stdout.decode("utf-8", errors="replace")
            raise RuntimeError(f"Mihomo config validation failed:\n{output}")

    def start(self) -> None:
        self._log_handle = self.log_path.open("wb")
        try:
            self._process = subprocess.Popen(
                [
                    str(self.binary),
                    "-d",
                    str(self.workdir),
                    "-f",
                    str(self.config_path),
                ],
                stdin=subprocess.DEVNULL,
                stdout=self._log_handle,
                stderr=subprocess.STDOUT,
            )
        except BaseException:
            self._log_handle.close()
            self._log_handle = None
            raise

    def assert_running(self) -> None:
        if self._process is None:
            raise RuntimeError("Mihomo was not started")
        returncode = self._process.poll()
        if returncode is not None:
            raise RuntimeError(
                f"Mihomo exited early with code {returncode}\n{self.log_text()[-4000:]}"
            )

    def wait_ready(self, ports: list[int], timeout: float = 10.0) -> None:
        pending = set(ports)
        deadline = time.monotonic() + timeout
        while pending and time.monotonic() < deadline:
            self.assert_running()
            for port in list(pending):
                try:
                    with socket.create_connection((LOOPBACK_HOST, port), timeout=0.2):
                        pending.remove(port)
                except OSError:
                    pass
            if pending:
                time.sleep(0.05)
        if pending:
            raise RuntimeError(
                f"Mihomo listeners did not become ready on ports {sorted(pending)}"
            )

    def stop(self) -> None:
        try:
            if self._process is not None and self._process.poll() is None:
                try:
                    self._process.terminate()
                except OSError:
                    pass
                try:
                    self._process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    if self._process.poll() is None:
                        try:
                            self._process.kill()
                        except OSError:
                            pass
                    self._process.wait(timeout=5)
                if self._process.poll() is None:
                    raise RuntimeError("Mihomo process did not exit")
        finally:
            if self._log_handle is not None:
                self._log_handle.flush()
                self._log_handle.close()
                self._log_handle = None
            if self.log_path.exists():
                self._log_data = self.log_path.read_bytes()

    def log_text(self) -> str:
        if self._log_data:
            return self._log_data.decode("utf-8", errors="replace")
        if self.log_path.exists():
            return self.log_path.read_text(encoding="utf-8", errors="replace")
        return ""


def build_config(
    *,
    socks_a_port: int,
    socks_b_port: int,
    mixed_port: int,
    chain_port: int,
    exit_a_port: int,
    exit_b_port: int,
    front_port: int,
) -> str:
    return f"""\
mixed-port: 0
port: 0
socks-port: 0
redir-port: 0
tproxy-port: 0
allow-lan: false
bind-address: 127.0.0.1
mode: rule
log-level: info
ipv6: false
geo-auto-update: false
profile:
  store-selected: false
  store-fake-ip: false
dns:
  enable: false
sniffer:
  enable: false
tun:
  enable: false
listeners:
  - name: socks-exit-a
    type: socks
    listen: 127.0.0.1
    port: {socks_a_port}
    udp: true
    proxy: exit-a
  - name: socks-exit-b
    type: socks
    listen: 127.0.0.1
    port: {socks_b_port}
    udp: true
    proxy: exit-b
  - name: mixed-in
    type: mixed
    listen: 127.0.0.1
    port: {mixed_port}
    udp: true
  - name: chain-in
    type: socks
    listen: 127.0.0.1
    port: {chain_port}
    udp: false
    proxy: front-via-exit-a
proxies:
  - name: exit-a
    type: socks5
    server: 127.0.0.1
    port: {exit_a_port}
    udp: true
  - name: exit-b
    type: socks5
    server: 127.0.0.1
    port: {exit_b_port}
    udp: true
  - name: front-via-exit-a
    type: socks5
    server: 127.0.0.1
    port: {front_port}
    udp: false
    dialer-proxy: exit-a
rules:
  - AND,((IN-NAME,mixed-in),(NETWORK,UDP)),exit-b
  - AND,((IN-NAME,mixed-in),(NETWORK,TCP)),exit-a
  - MATCH,REJECT
"""


def require_equal(actual: object, expected: object, description: str) -> None:
    if actual != expected:
        raise AssertionError(f"{description}: expected {expected!r}, got {actual!r}")


def require_event_targets(
    events: list[ProxyEvent],
    kind: str,
    targets: list[tuple[str, int]],
    description: str,
) -> None:
    require_equal(
        [(event.kind, event.target_host, event.target_port) for event in events],
        [(kind, host, port) for host, port in targets],
        description,
    )


def run_udp_isolation(routes: list[tuple[str, int, MockSocks5Server, UdpEchoServer]]) -> None:
    """Two different loopback IPs must be able to reuse the same UDP source port."""
    rounds = 8
    barrier = threading.Barrier(len(routes))

    def exchange(source, port, proxy, target, udp):
        endpoint = udp.getsockname()
        mark = proxy.mark()
        with contextlib.closing(Socks5UdpAssociation(port, source, udp, endpoint)) as link:
            require_equal(endpoint, (source, shared_port), "UDP source")
            require_equal(link.control.sock.getsockname()[0], source, "TCP control source")
            expected = []
            for i in range(rounds):
                payload = f"{source}-{i}".encode("ascii")
                expected.append(ProxyEvent("udp", LOOPBACK_HOST, target.port, payload))
                barrier.wait(timeout=5)
                link.send(LOOPBACK_HOST, target.port, payload)
                require_equal(
                    link.receive(),
                    (LOOPBACK_HOST, target.port, target.response_for(payload), link.relay),
                    f"{source} reply {i}",
                )
            require_equal(proxy.events_since(mark), expected, f"{source} isolated UDP traffic")
            if select.select([udp], [], [], 0.25)[0]:
                raise AssertionError(f"unexpected extra datagram on {source}")

    with contextlib.ExitStack() as stack:
        for _ in range(50):
            sockets = []
            shared_port = 0
            try:
                for source, *_ in routes:
                    sock = stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
                    sock.bind((source, shared_port))
                    shared_port = sock.getsockname()[1]
                    sockets.append(sock)
                break
            except OSError:
                stack.close()
        else:
            raise RuntimeError("could not bind loopback sources to one UDP port")

        with ThreadPoolExecutor(max_workers=len(routes)) as pool:
            jobs = [pool.submit(exchange, *route, udp) for route, udp in zip(routes, sockets)]
            try:
                for job in jobs:
                    job.result(timeout=20)
            except BaseException:
                barrier.abort()
                stack.close()
                raise
    print(f"[PASS] UDP source isolation on port {shared_port}, {rounds} concurrent rounds each")


def run_ipv6_socks(binary: Path) -> None:
    """Exercise the bundled listener, with no packet capture or external network."""
    host = "::1"
    with contextlib.ExitStack() as stack:
        def bind(kind):
            sock = stack.enter_context(socket.socket(socket.AF_INET6, kind))
            sock.settimeout(5)
            sock.bind((host, 0))
            return sock

        with bind(socket.SOCK_STREAM) as reservation:
            port = reservation.getsockname()[1]
        home = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="netch-mihomo-ipv6-")))
        core = MihomoProcess(binary.resolve(), home)
        core.config_path.write_text(f"""
ipv6: true
geo-auto-update: false
listeners:
  - name: local
    type: socks
    listen: "::1"
    port: {port}
    udp: true
    users:
      - username: user
        password: loopback
    proxy: DIRECT
rules:
  - MATCH,REJECT
""", encoding="utf-8")
        core.validate()
        core.start()
        stack.callback(core.stop)
        deadline = time.monotonic() + 10
        while True:
            core.assert_running()
            try:
                with socket.create_connection((host, port), timeout=0.25):
                    break
            except OSError:
                if time.monotonic() >= deadline:
                    raise
                time.sleep(0.05)

        def authenticate(control, password):
            control.sendall(b"\x05\x01\x02")
            require_equal(recv_exact(control, 2), b"\x05\x02", "SOCKS5 authentication method")
            control.sendall(b"\x01\x04user" + bytes([len(password)]) + password)
            return recv_exact(control, 2)

        def ipv6(address, target_port):
            return b"\x04" + socket.inet_pton(socket.AF_INET6, address) + struct.pack("!H", target_port)

        with socket.create_connection((host, port), timeout=5) as denied:
            if authenticate(denied, b"incorrect") == b"\x01\x00":
                raise AssertionError("Mihomo accepted an incorrect password")

        tcp = bind(socket.SOCK_STREAM)
        tcp.listen()
        with socket.create_connection((host, port), timeout=5) as control:
            require_equal(authenticate(control, b"loopback"), b"\x01\x00", "authentication")
            control.sendall(b"\x05\x01\x00" + ipv6(host, tcp.getsockname()[1]))
            require_equal(read_socks_reply(control)[0], 0, "IPv6 CONNECT")
            control.sendall(b"probe")
            with tcp.accept()[0] as peer:
                peer.settimeout(5)
                require_equal(recv_exact(peer, 5), b"probe", "IPv6 TCP request")
                peer.sendall(b"reply")
                require_equal(recv_exact(control, 5), b"reply", "IPv6 TCP response")

        targets = [bind(socket.SOCK_DGRAM), bind(socket.SOCK_DGRAM)]
        for attempt in range(2):
            # Close the control channel and rebuild the association for the same destinations.
            with socket.create_connection((host, port), timeout=5) as control, bind(socket.SOCK_DGRAM) as udp:
                require_equal(authenticate(control, b"loopback"), b"\x01\x00", "authentication")
                control.sendall(b"\x05\x03\x00" + ipv6("::", 0))
                status, address, relay_port = read_socks_reply(control)
                require_equal(status, 0, "IPv6 UDP ASSOCIATE")
                if address not in ("::", host) or relay_port == 0:
                    raise AssertionError(f"unexpected relay [{address}]:{relay_port}")
                relay = (host, relay_port)
                expected = []
                for index, target in enumerate(targets):
                    payload = bytes([attempt, index])
                    target_port = target.getsockname()[1]
                    udp.sendto(b"\0\0\0" + ipv6(host, target_port) + payload, relay)
                    received, source = target.recvfrom(4096)
                    require_equal(received, payload, "UDP request")
                    target.sendto(b"reply" + received, source)
                    expected.append((host, target_port, b"reply" + payload))
                replies = []
                for _ in targets:
                    packet, source = udp.recvfrom(4096)
                    require_equal(source[:2], relay, "UDP relay")
                    replies.append(decode_udp_packet(packet))
                require_equal(sorted(replies), sorted(expected), "UDP destination and payload pairs")
        core.assert_running()
        print("[PASS] IPv6 authentication, CONNECT, multi-target UDP ASSOCIATE and reconnection")


def run_all_tests(repo_root: Path) -> None:
    binary = next((repo_root / p for p in MIHOMO_CANDIDATES if (repo_root / p).is_file()), None)
    if binary is None:
        raise FileNotFoundError(f"No Mihomo binary under {repo_root}: {MIHOMO_CANDIDATES}")
    print(f"Mihomo binary: {binary}")
    with contextlib.ExitStack() as stack:
        def start(server):
            stack.callback(server.close)
            return server

        a, b, exit_node = [start(MockSocks5Server(name)) for name in ("a", "b", "exit")]
        proxies = (a, b, exit_node)
        tcp_a, tcp_b, tcp_mixed, tcp_chain = [start(TcpEchoServer(tag)) for tag in ("a", "b", "mixed", "chain")]
        udp_a, udp_b, udp_mixed = [start(UdpEchoServer(tag)) for tag in ("a", "b", "mixed")]
        used = {s.port for s in (*proxies, tcp_a, tcp_b, tcp_mixed, tcp_chain, udp_a, udp_b, udp_mixed)}
        ports = [allocate_shared_tcp_udp_port(used) for _ in range(4)]
        port_a, port_b, mixed, chain = ports
        home = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="netch-mihomo-loopback-")))
        mihomo = MihomoProcess(binary.resolve(), home)
        config = build_config(
            socks_a_port=port_a, socks_b_port=port_b, mixed_port=mixed, chain_port=chain,
            exit_a_port=a.port, exit_b_port=b.port, front_port=exit_node.port,
        )
        mihomo.config_path.write_text(config, encoding="utf-8")
        mihomo.validate()
        mihomo.start()
        stack.callback(mihomo.stop)

        def check(port, target, hops):
            marks = {proxy: proxy.mark() for proxy in proxies}
            payload = f"{target.label}-payload\n".encode("ascii")
            if isinstance(target, UdpEchoServer):
                kind = "udp"
                reply, _ = udp_request_via_socks(port, LOOPBACK_HOST, target.port, payload)
            else:
                kind = "tcp"
                reply = tcp_request_via_socks(port, LOOPBACK_HOST, target.port, payload)
            require_equal(reply, target.response_for(payload), f"{kind} {target.label} response")
            for proxy in proxies:
                targets = [(LOOPBACK_HOST, hops[proxy].port)] if proxy in hops else []
                require_event_targets(proxy.events_since(marks[proxy]), kind, targets, proxy.label)
            print(f"[PASS] {kind} {target.label} via " + " -> ".join(p.label for p in hops))

        try:
            mihomo.wait_ready(ports)
            check(port_a, tcp_a, {a: tcp_a})
            check(port_b, tcp_b, {b: tcp_b})
            check(mixed, tcp_mixed, {a: tcp_mixed})
            check(mixed, udp_mixed, {b: udp_mixed})
            check(chain, tcp_chain, {a: exit_node, exit_node: tcp_chain})
            run_udp_isolation([(UDP_SOURCE_A, port_a, a, udp_a), (UDP_SOURCE_B, port_b, b, udp_b)])
            mihomo.assert_running()
        except BaseException:
            print(mihomo.log_text()[-6000:], file=sys.stderr)
            raise
    if home.exists():
        raise AssertionError(f"temporary directory was not removed: {home}")
    run_ipv6_socks(binary)
    print("PASS: all Mihomo loopback integration scenarios succeeded")


if __name__ == "__main__":
    run_all_tests(Path(__file__).resolve().parent.parent)
