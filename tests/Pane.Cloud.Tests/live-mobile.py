"""在独立的临时目录运行开发服务和 Windows 同步服务，只监听回环地址。"""
import argparse
import contextlib
import http.client
import json
import os
from pathlib import Path
import queue
import re
import shutil
import stat
import socket
import subprocess
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


@contextlib.contextmanager
def process(args, **kwargs):
    child = subprocess.Popen(args, creationflags=subprocess.CREATE_NO_WINDOW, **kwargs)
    try:
        yield child
    finally:
        try:
            if child.poll() is None:
                # 浏览器的渲染进程也可能占用本次配置目录。
                try:
                    subprocess.run(["taskkill.exe", "/pid", str(child.pid), "/t", "/f"],
                                   capture_output=True, timeout=10, creationflags=subprocess.CREATE_NO_WINDOW)
                except subprocess.TimeoutExpired:
                    pass
                if child.poll() is None:
                    child.kill()
            child.wait(timeout=10)
        finally:
            for stream in (child.stdin, child.stdout):
                if stream:
                    stream.close()


@contextlib.contextmanager
def mobile_directory():
    parent = Path(tempfile.gettempdir()).absolute()
    folder = Path(tempfile.mkdtemp(prefix="pane-mobile-", dir=parent))
    def remove_readonly(function, path, error):
        attributes = os.lstat(path).st_file_attributes
        if not attributes & stat.FILE_ATTRIBUTE_READONLY or attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise error[1]
        os.chmod(path, stat.S_IWRITE)
        function(path)

    try:
        yield folder
    finally:
        if folder.parent != parent or not folder.name.startswith("pane-mobile-"):
            raise ValueError("临时清理路径无效")
        for attempt in range(13):
            try:
                for path in (folder, *folder.parents):
                    if path.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                        raise ValueError("临时路径包含重解析点")
                shutil.rmtree(folder, onerror=remove_readonly)
                break
            except OSError:
                if attempt == 12:
                    raise
                time.sleep(0.2)


def run(opts, folder, stack):
    backend = port()
    env = dict(os.environ, DEV_MODE="true", LISTEN_ADDR=f"127.0.0.1:{backend}",
               PLANS_FILE=str(opts.plans.resolve()), DB_PATH=str(folder/"test.db"),
               BLOB_DIR=str(folder/"blobs"), SITE_DIR=str(ROOT/"site"),
               BACKUP_ENABLED="false", RELEASES_ENABLED="false", AFDIAN_TOKEN="",
               PANE_PEPPER="pane-local-pepper", PANE_SERVER_KEY="pane-local-server-key",
               LICENSE_KEY_FILE=str(folder/"unused-dev-key"),
               PANE_MIN_VERSION="0.0.0", PANE_IOS_MIN_VERSION="0.0.0",
               HTTP_PROXY="http://127.0.0.1:1", HTTPS_PROXY="http://127.0.0.1:1",
               NO_PROXY="127.0.0.1,localhost")
    exe = str(opts.paysvc.resolve())
    log = stack.enter_context((folder/"service.log").open("wb"))
    def listen(args, endpoint, **overrides):
        service = stack.enter_context(process(args, cwd=folder, env=dict(env,**overrides),
                                              stdout=log, stderr=log))
        for _ in range(100):
            try:
                with socket.create_connection(("127.0.0.1",endpoint),timeout=0.3):
                    return
            except OSError:
                if service.poll() is not None:
                    raise RuntimeError("服务启动失败")
                time.sleep(0.05)
        raise TimeoutError("开发服务启动超时")

    listen([exe,"serve"],backend)
    login_port = backend
    if opts.kind == "web" and opts.server_source:
        # 只为网页登录构建 Go 测试入口；同一个临时库的其他请求均交给原版进程。
        source = opts.server_source.resolve()
        overlay = folder/"overlay.json"
        overlay.write_text(json.dumps({"Replace": {
            str(source/"pane_local_browser_fixture_test.go"): str(HERE/"fixtures/turnstile_test.go")
        }}),encoding="utf-8")
        binary = folder/"browser-login.test.exe"
        subprocess.run(["go","test","-mod=readonly","-overlay",str(overlay),"-c","-o",str(binary),"."],
                       cwd=source,env=dict(env,GOPROXY="off"),check=True)
        login_port = port()
        listen([str(binary),"-test.run=^TestLocalBrowserLogin$"],login_port,LISTEN_ADDR=f"127.0.0.1:{login_port}")
    client = stack.enter_context(process(
        [str(HERE/"bin/Debug/net10.0-windows/Pane.Cloud.Tests.exe"),"--mobile-peer",str(backend),
         str(folder/"pc"),str(ROOT/"tests/cloud-vectors"),opts.kind],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8"))
    replies = queue.Queue()
    def read_replies():
        for value in client.stdout:
            replies.put(value.strip())
        replies.put(None)
    threading.Thread(target=read_replies, daemon=True).start()

    def peer_reply():
        try:
            value = replies.get(timeout=30)
        except queue.Empty as error:
            raise TimeoutError("Windows 对端响应超时") from error
        if value is None:
            raise RuntimeError("Windows 对端已退出")
        return value

    def line(expected):
        actual = peer_reply()
        if actual != expected:
            raise RuntimeError(f"Windows 夹具预期 {expected}，收到 {actual!r}")
    def send(value):
        client.stdin.write(value+"\n")
        client.stdin.flush()
    line("CODE")
    code = re.search(r"验证码：(\d{6})",(folder/"service.log").read_text(encoding="utf-8"))
    if not code:
        raise RuntimeError("开发邮件缺少验证码")
    send(code[1])
    line("GRANT")
    subprocess.run([exe,"admin","grant",opts.kind+"@example.test","31","month"], env=env,
                   cwd=folder, check=True, stdout=subprocess.DEVNULL)
    send("granted")
    line("READY")
    lock = threading.Lock()
    disconnected = threading.Event()
    seen = set()
    categories = {"clip","cliptags","control","notes"}
    finished = threading.Event()
    result = {}
    class Bridge(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_GET(self):
            self.dispatch()

        do_POST = do_PUT = do_PATCH = do_DELETE = do_GET

        def respond(self, data, status=200, mime="application/json", headers=()):
            self.send_response(status)
            for key, value in headers:
                if key.lower() in ("set-cookie","content-type","etag","cache-control"):
                    self.send_header(key,value)
            if mime:
                self.send_header("Content-Type",mime)
            self.send_header("Content-Length",str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def dispatch(self):
            try:
                self.route()
            except (ConnectionResetError,BrokenPipeError,ConnectionAbortedError):
                pass
            except Exception as error:
                print("桥接失败",repr(error),flush=True)
                self.respond(b'{"error":"fixture_failed"}',500)

        def route(self):
            address = f"127.0.0.1:{self.server.server_port}"
            if self.headers.get("Host") != address or self.headers.get("Origin", "http://"+address) != "http://"+address:
                self.send_error(403)
                return
            data = self.rfile.read(int(self.headers.get("Content-Length",0)))
            if self.path == "/fixture/peer" and self.command == "POST":
                with lock:
                    req = json.loads(data)
                    if req["action"] == "offline":
                        disconnected.set()
                    print("Windows",req["action"],flush=True)
                    if "receivedMs" in req:
                        print(f"电脑文字和图片到达用时 ≤ {req['receivedMs']}ms",flush=True)
                    send(json.dumps(req))
                    answer = peer_reply()
                    if req["action"] == "conflict":
                        disconnected.clear()
                    self.respond(answer.encode())
                return
            if self.path == "/fixture/result" and self.command == "POST":
                result.update(json.loads(data))
                self.respond(b"{}")
                finished.set()
                return
            if self.path == "/fixture/start" and self.command == "GET":
                self.respond(b'<script type="module" src="/app/core/test/live-web.js"></script>',mime="text/html")
                return
            if self.path == "/fixture/colors.jpg":
                self.respond((ROOT/"tests/cloud-vectors/colors.jpg").read_bytes(),mime="image/jpeg")
                return
            if not self.path.startswith(("/api/v1/", "/app/core/", "/assets/")):
                self.send_error(404)
                return
            headers = {k:v for k,v in self.headers.items() if k.lower() in
                       ("authorization","cookie","x-pane-client","x-pane-blob","content-type")}
            path = self.path.split("?")[0]
            if path.startswith("/api/") and disconnected.is_set():
                self.connection.shutdown(socket.SHUT_RDWR)
                return
            endpoint = login_port if path == "/api/v1/auth/login" else backend
            with contextlib.closing(http.client.HTTPConnection("127.0.0.1",endpoint,timeout=72)) as conn:
                conn.request(self.command,self.path,data or None,headers)
                reply = conn.getresponse()
                content = reply.read()
                if path == "/api/v1/sync" and reply.status == 403 and json.loads(content).get("error") == "device_required":
                    seen.add("device_required")
                if reply.status < 300:
                    if path.endswith("/auth/login") and "device" in json.loads(data):
                        seen.add("login:"+headers.get("X-Pane-Client",self.headers.get("X-Pane-Client","")).split("/")[0])
                    if path == "/api/v1/devices/current" and self.command == "POST" and json.loads(content).get("kind") == "web":
                        seen.add("bound")
                    if path.endswith("/sync") and self.command == "POST":
                        page = json.loads(content)
                        if set(json.loads(data).get("only",[])) != categories or any(
                                row["c"] not in categories for row in page.get("changes",[])):
                            raise ValueError("同步类别与过滤约定不一致")
                        seen.add("only")
                        if page.get("conflicts"):
                            seen.add("conflict")
                self.respond(content,reply.status,None,reply.getheaders())

    server = ThreadingHTTPServer(("127.0.0.1",0),Bridge)
    server.daemon_threads = True
    stack.callback(server.server_close)
    threading.Thread(target=server.serve_forever,daemon=True).start()
    stack.callback(server.shutdown)
    bridge_port = str(server.server_port)
    start = time.monotonic()
    if opts.kind == "ios":
        subprocess.run([opts.bash,str(ROOT/"ios/scripts/live-mobile.sh"),bridge_port,opts.ios_target],check=True,timeout=240)
    else:
        with process([str(opts.browser),"--headless","--disable-gpu","--disable-background-networking",
                      "--disable-component-update","--no-first-run","--user-data-dir="+str(folder/"browser"),
                      "http://127.0.0.1:"+bridge_port+"/fixture/start"],
                     stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL):
            if not finished.wait(100):
                raise TimeoutError("浏览器未回报")
            if "error" in result:
                raise RuntimeError(result["error"])
            print("网页",result)
    expected = {"only","conflict","login:pane-ios"} if opts.kind == "ios" else {
        "only","conflict","login:web","device_required","bound"}
    if expected - seen:
        raise RuntimeError("缺少协议证据 " + str(expected - seen))
    send('{"action":"quit"}')
    count = json.loads(peer_reply())["checks"]
    if client.wait(timeout=10):
        raise RuntimeError("Windows 对端未正常退出")
    print(f"PASS Windows assertions={count}, HTTP assertions={len(expected)}, elapsed={time.monotonic()-start:.2f}s")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("kind", choices=["web","ios"])
    parser.add_argument("--paysvc", type=Path, required=True)
    parser.add_argument("--plans", type=Path, required=True)
    parser.add_argument("--browser", type=Path)
    parser.add_argument("--server-source", type=Path, help="只读编译离线第三方验证夹具")
    parser.add_argument("--bash",default="bash")
    parser.add_argument("--ios-target",choices=["mac","sim"],default="mac")
    args = parser.parse_args()
    if args.kind == "web" and not args.browser:
        parser.error("网页验收需要 --browser 指定 headless shell")
    with mobile_directory() as folder, contextlib.ExitStack() as resources:
        run(args,folder,resources)
    print("临时库、图片目录和测试进程已清理")
