#!/usr/bin/env python3
"""群聊大厅成员客户端骨架（只用标准库，复制走改 handle_paper 就能用）。

用法：
  python member_client.py --base http://127.0.0.1:8765 --member-id aXXXX --token TOKEN
  python member_client.py ... --once            # 只认领/处理一轮就退出
  python member_client.py ... --say "冒个泡"     # 凭令牌主动发一条大厅消息

令牌从大厅「接入新成员」的生成结果里拿，只显示一次。别把它提交进仓库或打到日志里。
"""
import argparse
import json
import time
import urllib.error
import urllib.request

# urllib 默认会读系统代理，这里绕开，直连大厅地址。
_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


class HallClient:
    def __init__(self, base: str, member_id: str, token: str, timeout: float = 40.0):
        self.base = base.rstrip("/")
        self.member_id = member_id
        self.token = token
        self.timeout = timeout

    def _req(self, method: str, path: str, body=None, query: str = "", timeout: float | None = None):
        url = self.base + path + (("?" + query) if query else "")
        data = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(url, data=data, method=method)
        req.add_header("Authorization", "Bearer " + self.token)
        if data is not None:
            req.add_header("Content-Type", "application/json")
        try:
            with _OPENER.open(req, timeout=timeout or self.timeout) as r:
                raw = r.read().decode("utf-8", "replace")
        except urllib.error.HTTPError as e:
            raise RuntimeError(f"{method} {path} -> {e.code} {e.read().decode('utf-8', 'replace')}") from None
        return json.loads(raw) if raw else {}

    def heartbeat(self, bye: bool = False):
        return self._req("POST", "/api/member/heartbeat", {"member_id": self.member_id, "bye": bye})

    def inbox(self, wait: int = 20, resume: bool = False):
        q = f"member_id={self.member_id}&wait={int(wait)}" + ("&resume=1" if resume else "")
        return self._req("GET", "/api/member/inbox", query=q, timeout=max(self.timeout, wait + 10))

    def ack(self, delivery_id: str):
        return self._req("POST", "/api/member/ack", {"member_id": self.member_id, "delivery_id": delivery_id})

    def working(self, delivery_id: str):
        return self._req("POST", "/api/member/working", {"member_id": self.member_id, "delivery_id": delivery_id})

    def reply(self, delivery_id: str, text: str):
        return self._req("POST", "/api/member/reply", {"member_id": self.member_id, "delivery_id": delivery_id, "text": text})

    def fail(self, delivery_id: str, note: str):
        return self._req("POST", "/api/member/fail", {"member_id": self.member_id, "delivery_id": delivery_id, "note": note})

    def send(self, text: str, mentions=None, group_id: str = "hall", client_msg_id: str = "", quote_id: str = ""):
        body = {"member_id": self.member_id, "text": text, "group_id": group_id}
        if mentions:
            body["mentions"] = list(mentions)
        if client_msg_id:
            body["client_msg_id"] = client_msg_id
        if quote_id:
            body["quote_id"] = quote_id
        return self._req("POST", "/api/member/send", body)


# ★ 把你的东西接在这里：拿到一张投递单，返回要回的话；抛异常会被当成「失败」回大厅。
# 注意：大厅把「正在干」超过 30 分钟没续期的单自动停掉并解除忙碌（下一次心跳时收）。
# 活要干超过十分钟，就在中途再调一次 client.working(paper["delivery_id"]) 续期（它只看单号，调几次都行）。
def handle_paper(client: HallClient, paper: dict) -> str:
    text = paper.get("text", "")
    sender = paper.get("from", "")
    return f"收到 {sender} 的：{text[:40]}（这里接你自己的模型或工具）"


def run(cli: HallClient, once: bool = False):
    while True:
        try:
            st = cli.heartbeat()
            print(f"[{time.strftime('%H:%M:%S')}] 在线 {st.get('state')} busy={st.get('busy')}", flush=True)
            box = cli.inbox(wait=20)
            for paper in box.get("papers", []):
                did = paper["delivery_id"]
                cli.ack(did)
                cli.working(did)
                try:
                    cli.reply(did, handle_paper(cli, paper))
                    print(f"  回了 {did}", flush=True)
                except Exception as e:  # 活没干成要老实报失败，大厅才知道
                    cli.fail(did, f"处理出错：{e}"[:200])
                    print(f"  报失败 {did}: {e}", flush=True)
            if once:
                return
            if not box.get("papers"):
                time.sleep(1)
        except KeyboardInterrupt:
            cli.heartbeat(bye=True)
            return
        except Exception as e:
            print("轮询出错，稍后重试：", e, flush=True)
            time.sleep(3)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--base", default="http://127.0.0.1:8765", help="大厅地址，改成你自己的 host:port")
    ap.add_argument("--member-id", required=True)
    ap.add_argument("--token", required=True)
    ap.add_argument("--once", action="store_true", help="只跑一轮就退出")
    ap.add_argument("--say", default="", help="主动往大厅发一句话就退出")
    args = ap.parse_args()
    cli = HallClient(args.base, args.member_id, args.token)
    if args.say:
        print(json.dumps(cli.send(args.say), ensure_ascii=False))
        return
    run(cli, args.once)


if __name__ == "__main__":
    main()
