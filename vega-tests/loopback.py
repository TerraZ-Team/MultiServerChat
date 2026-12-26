"""Three Vega processes communicating via named pipes. Synthetic Terraria329 clients on loopback."""
import argparse
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import struct
import subprocess
import tempfile
import time
import uuid
from contextlib import ExitStack, contextmanager


def text(value):
    raw = value.encode("utf8")
    assert len(raw) < 128
    return bytes([len(raw)]) + raw


def frame(packet, data=b""):
    return struct.pack("<HB", len(data) + 3, packet) + data


class Client:
    # Minimal Terraria329 handshake matching the other Vega plugin fixture clients.
    def __init__(self, server, name):
        self.sock = socket.create_connection(("127.0.0.1", server.port), timeout=10)
        self.messages = []
        self.sock.sendall(frame(1, text("Terraria329")))
        spawn = None
        spawned = False
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            key, data = self.receive()
            if key == 37:
                self.sock.sendall(frame(38, text(server.password)))
            elif key == 3:
                slot = data[0]
                info = struct.pack("<BBBfB", slot, 0, 1, 0, 0) + text(name)
                info += struct.pack("<BHB", 0, 1023, 0) + bytes([96, 88, 112] * 7 + [0] * 3)
                items = [*range(139), *range(299, 339), *range(499, 540), *range(700, 740), *range(900, 990)]
                self.sock.sendall(b"".join([
                    frame(4, info), frame(68, text(str(uuid.uuid4()))),
                    frame(16, struct.pack("<Bhh", slot, 100, 100)),
                    frame(42, struct.pack("<Bhh", slot, 20, 20)),
                    frame(50, bytes([slot, 0, 0])),
                    frame(147, struct.pack("<BBH", slot, 0, 1023)),
                    frame(164, bytes([slot, 0, 0, 0])),
                    *(frame(5, struct.pack("<BHHBHB", slot, i, int(i == 0), 0, 3509 if i == 0 else 0, 0))
                      for i in items),
                    frame(6)
                ]))
            elif key == 7 and spawn is None:
                spawn = struct.unpack_from("<hh", data, 10)
                self.sock.sendall(frame(8, struct.pack("<iiB", -1, -1, 0)))
            elif key == 49 and not spawned:
                self.sock.sendall(frame(12, struct.pack("<BhhihhBB", slot, *spawn, 0, 0, 0, 0, 1)))
                spawned = True
            elif key == 12 and not spawned and data[0] == slot:
                self.sock.sendall(frame(12, data[:1] + b"\xff" * 4 + data[5:]))
                spawned = True
            elif key == 129:
                self.sock.sendall(frame(13, struct.pack("<6Bff", slot, 0, 0, 0, 0, 0,
                    spawn[0] * 16 - 2, spawn[1] * 16 - 42)))
                return
        raise TimeoutError("No join completion")

    def read(self, length):
        data = bytearray()
        while len(data) < length:
            part = self.sock.recv(length - len(data))
            if not part:
                raise RuntimeError("Fixture connection closed")
            data.extend(part)
        return bytes(data)

    def receive(self):
        size, key = struct.unpack("<HB", self.read(3))
        data = self.read(size - 3)
        if key == 2:
            raise RuntimeError("Fixture disconnected")
        if key == 165:
            self.sock.sendall(frame(165, data))
        if key == 82 and data[:2] == b"\x01\x00":
            start, length, shift = 4, 0, 0
            while True:
                b = data[start]
                start += 1
                length |= (b & 127) << shift
                if b < 128:
                    break
                shift += 7
            self.messages.append(data[start:start + length].decode("utf8", "replace"))
        return key, data

    def send(self, message):
        self.sock.sendall(frame(82, b"\x01\x00" + text("") + text(message)))

    def expect(self, expected, forbidden=()):
        deadline = time.monotonic() + 5
        while time.monotonic() < deadline:
            while self.messages:
                line = self.messages.pop(0)
                assert not any(marker in line for marker in forbidden), "A filtered message reached the client."
                if expected in line:
                    return
            self.receive()
        raise AssertionError("Missing response: " + expected)


def write(path, value):
    path.write_text(json.dumps(value), encoding="utf8")


class Server:
    def __init__(self, name, port, prefix):
        self.name, self.port = name, port
        self.server_id = prefix + name.lower()
        self.password = secrets.token_hex(15)

    @contextmanager
    def start(self, root, args, servers, keys):
        root.mkdir()
        for name in ["libs", "runtimes"]:
            shutil.copytree(args.dist / name, root / name)
        if args.cluster_dll is not None:
            shutil.copyfile(args.cluster_dll, root / "libs/Vega.Cluster.dll")
        for f in args.dist.glob("Vega.Server.*"):
            shutil.copyfile(f, root / f.name)
        plugins = root / "ServerPlugins"
        plugins.mkdir()
        for f in (args.dist / "ServerPlugins").glob("Vega.Modules.*.dll"):
            shutil.copyfile(f, plugins / f.name)
        dll = Path(__file__).resolve().parent.parent / "vega/bin/Release/net11.0/MultiServerChat.dll"
        shutil.copyfile(dll, plugins / dll.name)
        (root / "Worlds").mkdir()
        (root / "Save").mkdir()
        world = root / "Worlds/fixture.wld"
        shutil.copyfile(args.world, world)
        config = root / "config"
        config.mkdir()
        write(config / "modules.json", dict(enabled=True, debounceMilliseconds=750, startupTimeoutMilliseconds=5000,
              unloadTimeoutMilliseconds=5000, faultThreshold=5, faultWindowSeconds=60, offlineInventoryPlugins=[]))
        write(config / "server.json", dict(defaultCulture="en-US", uiMode="plain", worldCacheEnabled=False, port=self.port,
              maximumPlayers=2, defaultSpawnRate=600, defaultMaximumSpawns=5, chatFormat="{1}{2}{3}: {4}"))
        write(config / "database.json", dict(provider="sqlite", sqlitePath="data/vega.db", connectionString=None,
              connectionStringEnvironmentVariable="MSC_FIXTURE_UNUSED", busyTimeoutMilliseconds=5000))
        template = Path(__file__).resolve().parent.parent / "examples" / self.name.lower()
        cluster = json.loads((template / "cluster.json").read_text(encoding="utf8"))
        assert cluster["transport"] == "pipe" and "listenPort" not in cluster
        assert cluster["serverId"] == self.name.lower()
        cluster["serverId"] = self.server_id
        node_keys = {}
        for peer in cluster["peers"]:
            assert "endpoint" not in peer
            peer["serverId"] = servers[peer["serverId"]].server_id
            for field in ("sendTokenEnvironmentVariable", "receiveTokenEnvironmentVariable"):
                key = peer[field]
                node_keys[key] = keys[key]
        write(config / "cluster.json", cluster)
        self.file = config / "plugins/MultiServerChat/multiserverchat.json"
        self.file.parent.mkdir(parents=True)
        self.settings = json.loads((template / "multiserverchat.json").read_text(encoding="utf8"))
        self.settings["Peers"] = [servers[name].server_id for name in self.settings["Peers"]]
        write(self.file, self.settings)
        env = {k: v for k, v in os.environ.items()
               if k.upper() in {"PATH", "DOTNET_ROOT", "SYSTEMROOT", "WINDIR", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA", "APPDATA"}}
        env.update(node_keys, VEGA_DEFAULT_CULTURE="en-US")
        self.output = root / "out.txt"
        with self.output.open("wb") as out:
            proc = subprocess.Popen([
                str(root / "Vega.Server.exe"), "--vega-ui=plain", "-world", str(world),
                "-savedirectory", str(root / "Save"), "-ip", "127.0.0.1", "-port", str(self.port),
                "-maxplayers", "2", "-password", self.password, "-noupnp"
            ], cwd=root, env=env, stdin=subprocess.PIPE, stdout=out, stderr=subprocess.STDOUT, bufsize=0,
               creationflags=subprocess.CREATE_NO_WINDOW)
            try:
                self.proc = proc
                yield
            except Exception:
                for line in self.log().splitlines():
                    if any(x in line for x in ["[Error]", "Exception", "[Critical]", "MultiServerChat", "cluster:"]):
                        if not any(x in line.lower() for x in ["token", "password", "secret", "setup", "auth"]):
                            print(line[:220])
                raise
            finally:
                if proc.poll() is None:
                    try:
                        self.command("exit-nosave")
                        proc.wait(timeout=10)
                    except (subprocess.TimeoutExpired, OSError):
                        if proc.poll() is None:
                            proc.terminate()
                        proc.wait(timeout=5)

    def log(self):
        return self.output.read_text(encoding="utf-8-sig", errors="replace")

    def ready(self):
        deadline = time.monotonic() + 55
        while self.proc.poll() is None and time.monotonic() < deadline:
            if "NetworkReady" in self.log():
                return
            time.sleep(.15)
        raise RuntimeError("Server failed to initialize: " + self.name)

    def command(self, text):
        self.proc.stdin.write((text + "\n").encode("utf-16-le"))
        self.proc.stdin.flush()


def run(args):
    with ExitStack() as ports:
        sockets = [ports.enter_context(socket.socket()) for _ in range(3)]
        for sock in sockets:
            sock.bind(("127.0.0.1", 0))
        a, b, c = [s.getsockname()[1] for s in sockets]
    prefix = "msc-fixture-" + secrets.token_hex(6) + "-"
    first, second, third = Server("Survival", a, prefix), Server("Fun", b, prefix), Server("Lobby", c, prefix)
    servers = {s.name.lower(): s for s in [first, second, third]}
    keys = {f"VEGA_{x}_TO_{y}".upper(): secrets.token_hex(32) for x in servers for y in servers if x != y}
    with tempfile.TemporaryDirectory(prefix="msc-fixture-") as folder, ExitStack() as stack:
        for current in servers.values():
            stack.enter_context(current.start(Path(folder) / current.name, args, servers, keys))
        for current in servers.values():
            current.ready()
        one = Client(first, "OneFixture")
        stack.callback(one.sock.close)
        lobby = Client(third, "LobbyFixture")
        stack.callback(lobby.sock.close)
        two = Client(second, "TwoFixture")
        stack.callback(two.sock.close)
        one.expect("[c/f44242:(Fun)] TwoFixture has joined.", forbidden=["LobbyFixture"])
        lobby.send("LobbyChat")
        one.expect("[c/f44242:(Lobby)] LobbyFixture: LobbyChat", forbidden=["LobbyFixture has joined."])
        two.expect("[c/f44242:(Lobby)] LobbyFixture: LobbyChat")
        one.send("Привет!")
        two.expect("[c/f44242:(Survival)] OneFixture: Привет!")
        lobby.expect("[c/f44242:(Survival)] OneFixture: Привет!", forbidden=["TwoFixture has joined."])
        two.send("/help")
        two.send("Hello")
        one.expect("[c/f44242:(Fun)] TwoFixture: Hello", forbidden=["(Survival)] OneFixture:", "(Fun)] TwoFixture: /help"])
        lobby.expect("[c/f44242:(Fun)] TwoFixture: Hello", forbidden=["TwoFixture has joined."])
        # Release the listener, test the surviving path, then reuse the same named pipe and secrets.
        lobby.sock.close()
        third.command("exit-nosave")
        assert third.proc.wait(timeout=15) == 0
        one.send("LobbyOffline")
        two.expect("(Survival)] OneFixture: LobbyOffline")
        with socket.socket() as unused:
            unused.bind(("127.0.0.1", 0))
            restarted = Server("Lobby", unused.getsockname()[1], prefix)
        stack.enter_context(restarted.start(Path(folder) / "Restart", args, servers, keys))
        restarted.ready()
        lobby = Client(restarted, "ReturnFixture")
        stack.callback(lobby.sock.close)
        one.send("BackOnline")
        lobby.expect("(Survival)] OneFixture: BackOnline", forbidden=["LobbyOffline"])
        lobby.send("ChannelRestored")
        one.expect("(Lobby)] ReturnFixture: ChannelRestored", forbidden=["ReturnFixture has joined."])
        first.settings["Peers"] = [third.server_id]
        write(first.file, first.settings)
        first.command("msc_reload")
        time.sleep(1)
        one.send("OnlyLobby")
        lobby.expect("(Survival)] OneFixture: OnlyLobby")
        two.send("SkipSurvival")
        lobby.expect("(Fun)] TwoFixture: SkipSurvival")
        lobby.send("Checkpoint")
        one.expect("(Lobby)] ReturnFixture: Checkpoint", forbidden=["SkipSurvival"])
        two.expect("(Lobby)] ReturnFixture: Checkpoint", forbidden=["OnlyLobby"])
        first.settings["Peers"] = [second.server_id, third.server_id]
        first.settings["DisplayChat"] = False
        write(first.file, first.settings)
        first.command("msc_reload")
        time.sleep(1)
        assert first.log().count("MultiServerChat settings reloaded.") >= 2
        two.send("NoRelay")
        time.sleep(.5)
        two.sock.close()
        one.expect("[c/f44242:(Fun)] TwoFixture has left.", forbidden=["NoRelay"])
        one.send("AfterLeave")
        lobby.expect("[c/f44242:(Survival)] OneFixture: AfterLeave", forbidden=["TwoFixture has left."])
        lobby.sock.close()
        first.file.write_text('{"Peers":["fun"],"ChatFormat":"{5}"}', encoding="utf8")
        first.command("msc_reload")
        time.sleep(1)
        assert "The previous settings are still active." in first.log()
        second_client = Client(second, "ThreeFixture")
        stack.callback(second_client.sock.close)
        one.expect("[c/f44242:(Fun)] ThreeFixture has joined.", forbidden=["ReturnFixture has left."])
        second_client.send("StillDisabled")
        time.sleep(.5)
        second_client.sock.close()
        one.expect("[c/f44242:(Fun)] ThreeFixture has left.", forbidden=["StillDisabled"])
        assert all("[Error] plugin:MultiServerChat" not in s.log() for s in [*servers.values(), restarted])
        print("PASS: three pipe servers, Unicode, all directions, join/leave, no echo or commands, peer restart, filtering, reload, validation")


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run without -O to keep assertions enabled.")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dist", type=Path, help="Fresh Windows Vega distribution with named-pipe cluster support")
    parser.add_argument("world", type=Path, help="Disposable test WLD")
    parser.add_argument("--cluster-dll", type=Path, help="Use a matching local Vega.Cluster.dll inside test copies")
    run(parser.parse_args())
