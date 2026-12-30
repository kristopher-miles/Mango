"""Browser regression for a saved 50-message conversation. See docs/design/webchat/README.md."""
import argparse
import json
import mimetypes
import statistics
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from playwright.sync_api import expect, sync_playwright


ROOT = Path(__file__).resolve().parents[2]
ASSETS = ROOT / "src/Mango/wwwroot"
SAMPLE = ROOT / "docs/design/webchat/long-chat.html"
SEED = """async rows => {
  const db = await new Promise((resolve, reject) => {
    const request = indexedDB.open("mango.webchat");
    request.onsuccess = () => resolve(request.result); request.onerror = () => reject(request.error);
  });
  const tx = db.transaction(["sessions", "turns"], "readwrite");
  const session = {id:"alder", model:"flash-next", settings:{}, mode:"chat", at:100, title:"The Alder Line"};
  tx.objectStore("sessions").put(session);
  rows.forEach(({prompt, answer}, i) => tx.objectStore("turns").put({
    id:"alder-"+i, session:session.id, at:i+1, mode:"chat", model:session.model, settings:{}, files:[],
    prompt, output:answer, complete:true
  }));
  await new Promise((resolve, reject) => { tx.oncomplete = resolve; tx.onabort = () => reject(tx.error); });
  db.close();
}"""
READ = """nodes => nodes.map(n => ({
  prompt:n.querySelector(":scope > p").textContent, answer:n.querySelector(".result p").textContent
}))"""
ASSET_PATHS = {"/": "webchat/index.html", "/studio.css": "webchat/studio.css", "/studio.js": "webchat/studio.js",
               **{"/"+f: f for f in ("mango.css", "theme.js", "mango.svg", "glyphs.svg")},
               **{"/"+f: "webchat/"+f for f in ("conversation.js", "controls.js")}}


class Replay(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path in ASSET_PATHS:
            path = self.server.assets / ASSET_PATHS[self.path]
            body = path.read_bytes()
            kind = mimetypes.guess_type(path)[0]
        elif self.path == "/v1/models":
            body = b'{"data":[{"id":"flash-next","capabilities":["chat"],"reasoning_efforts":["low","high"]}]}'
            kind = "application/json"
        elif self.path == "/v1/network/capacity":
            body = b'{}'
            kind = "application/json"
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Type", kind + ";charset=utf-8")
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        if self.path != "/v1/chat/completions":
            self.send_error(404)
            return
        self.server.request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        answer = self.server.answer
        def chunk(part):
            event = {"choices":[{"delta":{"content":part}}]}
            self.wfile.write(("data: " + json.dumps(event) + "\n\n").encode())
            self.wfile.flush()
        chunk(answer[:80])
        if not self.server.resume.wait(15):
            return
        # Deliver a burst followed by a large final event in the same read as [DONE].
        for i in range(80, 1424, 48):
            chunk(answer[i:i+48])
            time.sleep(.045)
        self.wfile.write(("data: " + json.dumps({"choices":[{"delta":{"content":answer[1424:]}}]}) +
                          '\n\ndata: {"choices":[],"usage":{"completion_tokens":701},"timings":{"predicted_per_second":51.2}}\n\ndata: [DONE]\n\n').encode())


def near_tail(page):
    return page.locator("#scroll").evaluate("s => s.scrollHeight - s.clientHeight - s.scrollTop")


def replay(browser, server, sample, mobile, args):
    size = {"width": 390, "height": 844} if mobile else {"width": 1440, "height": 900}
    name = "mobile" if mobile else "desktop"
    context = browser.new_context(viewport=size, has_touch=mobile, is_mobile=mobile)
    page = context.new_page()
    client = context.new_cdp_session(page)
    client.send("Performance.enable")
    if args.cpu_rate != 1:
        client.send("Emulation.setCPUThrottlingRate", {"rate":args.cpu_rate})
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    try:
        page.goto(f"http://127.0.0.1:{server.server_port}/")
        expect(page.locator("#send")).to_be_enabled()
        page.evaluate(SEED, sample[:-1])
        page.evaluate('localStorage.setItem("mango.webchat.key","local-replay")')
        page.reload()
        turns = page.locator("article.turn")
        expect(turns).to_have_count(24)
        expect(page.locator("#send")).to_be_enabled()
        assert near_tail(page) <= 2
        if not args.profile_only:
            page.locator("#prompt").fill("Another line of the draft.\n" * 12)
            page.evaluate("() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))")
            assert near_tail(page) <= 2, "A growing composer should keep the latest reply visible"
            page.locator("#prompt").fill("")
        page.evaluate("""() => {
          window.detached = 0;
          const prompts = new Set(Array.from(document.querySelectorAll(".turn > p"), p => p.textContent));
          new MutationObserver(records => { for (const r of records) for (const n of r.removedNodes)
            if (n.matches?.(".turn") && prompts.has(n.querySelector(":scope > p").textContent)) detached++;
          }).observe(document.querySelector("#turns"), {childList:true});
          window.longTasks = [];
          new PerformanceObserver(list => longTasks.push(...list.getEntries().map(e => e.duration)))
            .observe({entryTypes:["longtask"]});
        }""")
        server.resume.clear()
        if not args.profile_only:
            page.locator(".composer #effort").select_option("high")
        page.locator("#prompt").fill(sample[-1]["prompt"])
        def metric(name):
            return next(v["value"] for v in client.send("Performance.getMetrics")["metrics"] if v["name"] == name)
        start_task = metric("TaskDuration")
        page.locator("#send").click()
        expect(turns).to_have_count(25)
        expect(turns.last.locator(".result")).to_contain_text(sample[-1]["answer"][:75])
        expected = [{"role": role, "content": row[field]} for row in sample
                    for role, field in (("user","prompt"), ("assistant","answer"))][:-1]
        assert server.request["messages"] == expected
        if not args.profile_only:
            assert server.request["reasoning_effort"] == "high" and server.request["stream_options"]["include_usage"]
        if mobile and not args.profile_only:
            # Reopen the pending turn from IndexedDB before another stream token arrives.
            page.locator("#menu").click()
            page.keyboard.press("Escape")
            expect(page.locator("#menu")).to_be_focused()
            page.locator("#menu").click()
            page.locator("#new").click()
            expect(page.locator('#new-dialog [data-mode="images"]')).to_be_disabled()
            page.locator('#new-dialog [data-mode="chat"]').click()
            expect(turns).to_have_count(0)
            expect(page.locator("#cancel")).to_be_hidden()
            page.locator("#menu").click()
            page.get_by_role("button", name="The Alder Line", exact=True).click()
            expect(turns.last.locator(".result")).to_contain_text(sample[-1]["answer"][:75])
            turns.last.locator(".reply").evaluate("p => { window.partialReply = p.firstChild; }")
        if not mobile:
            anchor = turns.nth(11).locator(".result p")
            position = anchor.evaluate("""p => {
              const s = document.querySelector("#scroll"); p.scrollIntoView({block:"start"});
              const r = new Range(); r.setStart(p.firstChild, 8); r.setEnd(p.firstChild, 40);
              getSelection().removeAllRanges(); getSelection().addRange(r);
              return [s.scrollTop, getSelection().toString()];
            }""")
        server.resume.set()
        expect(page.locator("#cancel")).to_be_hidden(timeout=15000)
        task_ms = round((metric("TaskDuration") - start_task) * 1000, 1)
        assert turns.evaluate_all(READ) == sample
        detached = page.evaluate("detached")
        if not mobile:
            selection = page.evaluate("getSelection().toString()") == position[1]
            drift = abs(position[0] - page.locator("#scroll").evaluate("s => s.scrollTop"))
            if not args.profile_only:
                assert selection and drift <= 1 and detached == 0, (selection, drift, detached)
        elif not args.profile_only:
            assert near_tail(page) <= 2, "The final stream chunk should stay in view"
            assert turns.last.locator(".reply").evaluate("p => p.firstChild === window.partialReply")
        scroll = page.locator("#scroll")
        if not args.profile_only:
            scroll.focus()
            page.keyboard.press("Home")
            assert scroll.evaluate("s => s.scrollTop") <= 1
            page.keyboard.press("PageDown")
            assert scroll.evaluate("s => s.scrollTop") > 200
            if not mobile:
                page.locator("#prompt").fill("Keep this draft.")
                before = scroll.evaluate("s => s.scrollTop")
                page.locator('#sessions [aria-current="true"]').click()
                expect(page.locator("#prompt")).to_have_value("Keep this draft.")
                assert abs(before-scroll.evaluate("s => s.scrollTop")) <= 1
                page.locator("#prompt").fill("")
            scroll.focus()
            page.keyboard.press("End")
            assert near_tail(page) <= 2
            page.keyboard.press("PageUp")
            assert near_tail(page) > 200
            page.get_by_role("button", name="Jump to latest message").click()
            assert near_tail(page) <= 2
            page.keyboard.press("Home")
            assert scroll.evaluate("s => s.scrollTop") <= 1
        else:
            scroll.evaluate("s => { s.scrollTop=0; }")
        if mobile:
            for event, y in [("touchStart",510),("touchMove",420),("touchMove",240),("touchEnd",0)]:
                client.send("Input.dispatchTouchEvent", {"type":event,"touchPoints":[{"x":180,"y":y}] if y else []})
        else:
            box = scroll.bounding_box()
            page.mouse.move(box["x"] + box["width"] / 2, box["y"] + 200)
            page.mouse.wheel(0, 560)
        page.wait_for_function("document.querySelector('#scroll').scrollTop > 100")
        metrics = scroll.evaluate("""async s => {
          const frames = [], top = [], limit = s.scrollHeight - s.clientHeight;
          let previous;
          for (let i=0; i<=90; i++) {
            const now = await new Promise(requestAnimationFrame);
            if (previous !== undefined) frames.push(now-previous);
            previous = now;
            s.scrollTop = limit*i/90; top.push(s.scrollTop);
          }
          return {frames, distinct:new Set(top).size, height:s.clientHeight, content:s.scrollHeight,
            overflow:[document.documentElement.scrollWidth-innerWidth, s.scrollWidth-s.clientWidth],
            tasks:window.longTasks.slice(), dock:document.querySelector(".composer").getBoundingClientRect().bottom};
        }""")
        assert metrics["distinct"] > 85 and near_tail(page) <= 2
        assert metrics["overflow"] == [0, 0] and metrics["dock"] <= size["height"], metrics
        assert metrics["height"] >= size["height"] * .68, metrics["height"]
        page.add_init_script("""function savedHistoryFrame() {
          if (document.querySelector("#turns")?.childElementCount === 25)
            requestAnimationFrame(() => performance.mark("history-visible"));
          else requestAnimationFrame(savedHistoryFrame);
        }
        requestAnimationFrame(savedHistoryFrame);""")
        page.reload()
        expect(turns).to_have_count(25)
        assert turns.evaluate_all(READ) == sample and near_tail(page) <= 2
        if not args.profile_only:
            expect(turns.last.locator(".response-info")).to_contain_text("51.2 tok/s")
            expect(turns.last.locator(".response-info")).to_contain_text("701 tokens")
            expect(turns.first.locator(".response-info")).to_have_text("flash-next")
            expect(page.locator(".composer #model")).to_be_visible()
            expect(page.locator(".composer #effort")).to_have_value("high")
            expect(page.locator("main h1, main .modes")).to_have_count(0)
        ready_ms = page.wait_for_function('performance.getEntriesByName("history-visible")[0]?.startTime').json_value()
        if args.screenshots:
            args.screenshots.mkdir(parents=True, exist_ok=True)
            # Show a human question and its reply, including where the reply continues below the fold.
            if mobile:
                turns.nth(11).evaluate('e => e.scrollIntoView({block:"start"})')
            else:
                scroll.evaluate("s => s.scrollTop=0")
            page.screenshot(path=args.screenshots / f"long-chat-{name}.png")
        assert not errors, errors
        frames = sorted(metrics["frames"])
        return {"device":name, "viewport":list(size.values()), "cpuRate":args.cpu_rate, "transcriptPx":metrics["content"],
                "visiblePx":metrics["height"], "medianFrameMs":round(statistics.median(frames),1),
                "p95FrameMs":round(frames[85],1), "longTasksMs":metrics["tasks"], "sendThroughFinishTaskMs":task_ms,
                "savedHistoryFirstPaintMs":round(ready_ms),
                **({"previousArticlesDetached":detached, "selectionPreserved":selection, "readingDriftPx":drift}
                   if not mobile else {})}
    finally:
        server.resume.set()
        context.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--channel", default="msedge")
    parser.add_argument("--cpu-rate", type=int, default=1, help="Chromium CPU slowdown factor")
    parser.add_argument("--sample", type=Path, default=SAMPLE)
    parser.add_argument("--assets", type=Path, default=ASSETS)
    parser.add_argument("--profile-only", action="store_true", help="Measure the old renderer without requiring the regression fixes.")
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    with sync_playwright() as pw, ThreadingHTTPServer(("127.0.0.1",0), Replay) as server:
        browser = pw.chromium.launch(channel=args.channel)
        reader = browser.new_page()
        reader.goto(args.sample.resolve().as_uri())
        sample = reader.locator("article.turn").evaluate_all(READ)
        reader.get_by_role("link", name="Latest message").click()
        expect(reader.locator("article.turn").last).to_be_in_viewport()
        reader.get_by_role("link", name="First message").click()
        expect(reader.locator("article.turn").first).to_be_in_viewport()
        reader.close()
        assert len(sample) == 25 and all(len(row["answer"].split()) == 500 for row in sample)
        assert len({row["answer"] for row in sample}) == 25
        assert all(sum(row["prompt"].count(mark) for mark in ".?!") >= 2 for row in sample)
        server.assets, server.answer, server.resume = args.assets, sample[-1]["answer"], threading.Event()
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            for mobile in (False, True):
                print(json.dumps(replay(browser, server, sample, mobile, args)), flush=True)
        finally:
            server.shutdown()
            browser.close()


if __name__ == "__main__":
    main()
