using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Weirdo.BrokerHost;

/// <summary>One explicit request, one loopback port. No browser launch or background attachment.</summary>
internal static class BrowserContext
{
    private static readonly HttpClient Local = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { MaxResponseContentBufferSize = 256 * 1024 };

    private static InvalidOperationException Stale() => new("原网页或节点已失效，请重新选取。");

    public static async Task<JsonObject> CaptureAsync(int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var data = await Local.GetByteArrayAsync($"http://127.0.0.1:{port}/json/list", timeout.Token);
        if (JsonNode.Parse(data) is not JsonArray targets) throw new InvalidDataException("无效的 CDP 页面列表。");

        // /json/list order alone cannot identify the active window. The launcher itself
        // may already have taken OS focus, so also accept a single visible page.
        string? visible = null;
        var count = 0;
        foreach (var target in targets.OfType<JsonObject>())
        {
            if (target["type"]?.GetValue<string>() != "page" ||
                target["id"]?.GetValue<string>() is not { Length: 32 } id || !Guid.TryParseExact(id, "N", out _) ||
                PageUrl(target["url"]?.GetValue<string>()) == null) continue;
            if (++count > 16) throw new InvalidOperationException("候选页面过多，请聚焦目标页面后重试。");

            using var page = new Page(port, id, timeout.Token);
            await page.ConnectAsync();
            var visibility = await page.EvaluateAsync(
                "document.visibilityState !== 'visible' ? 0 : document.hasFocus() ? 2 : 1");
            switch (visibility["value"]?.GetValue<int>())
            {
                case 2: return await page.ReadAsync(null);
                case 1: visible = visible == null ? id : ""; break;
            }
        }
        if (string.IsNullOrEmpty(visible)) throw new InvalidOperationException("无法确定可见页面，请聚焦目标页面后重试。");
        using var single = new Page(port, visible, timeout.Token);
        await single.ConnectAsync();
        return await single.ReadAsync(null);
    }

    public static async Task<JsonObject> RefreshAsync(JsonObject anchor)
    {
        var port = anchor["port"]?.GetValue<int>() ?? 0;
        if (anchor["source"]?.GetValue<string>() != "cdp" || port is < 1 or > 65535 ||
            anchor["targetId"]?.GetValue<string>() is not { Length: 32 } id || !Guid.TryParseExact(id, "N", out _) ||
            !Guid.TryParseExact(anchor["loaderId"]?.GetValue<string>(), "N", out _) ||
            anchor["backendNodeId"]?.GetValue<int>() is not > 0 ||
            anchor["selector"]?.GetValue<string>() is not { Length: > 0 and <= 512 } ||
            anchor["url"]?.GetValue<string>() is not { Length: > 0 and <= 512 }) throw Stale();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var page = new Page(port, id, timeout.Token);
        await page.ConnectAsync();
        return await page.ReadAsync(anchor);
    }

    private static string? PageUrl(string? raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "file"))
            return null;
        var url = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return url.Length <= 512 ? url : null;
    }

    private sealed class Page(int port, string targetId, CancellationToken token) : IDisposable
    {
        private readonly ClientWebSocket socket = new();
        private readonly byte[] buffer = new byte[64 * 1024];
        private int sequence, world;

        public void Dispose() => socket.Dispose();

        public async Task ConnectAsync()
        {
            // Never follow an advertised debugger URL. The page target is Chromium's main frame.
            var endpoint = new Uri($"ws://127.0.0.1:{port}/devtools/page/{targetId}");
            await socket.ConnectAsync(endpoint, Local, token);
            var result = await CallAsync("Page.createIsolatedWorld", new()
            {
                ["frameId"] = targetId, ["worldName"] = "Weirdo.BrowserContext"
            });
            world = result["executionContextId"]!.GetValue<int>();
        }

        public async Task<JsonObject> EvaluateAsync(string expression)
        {
            var result = await CallAsync("Runtime.evaluate", new()
            {
                ["contextId"] = world, ["expression"] = expression, ["silent"] = true
            });
            return result["result"]!.AsObject();
        }

        private async Task<(string LoaderId, string Url)> DocumentAsync()
        {
            var frame = (await CallAsync("Page.getFrameTree"))["frameTree"]?["frame"];
            if (frame?["id"]?.GetValue<string>() != targetId ||
                frame["loaderId"]?.GetValue<string>() is not { } loader ||
                PageUrl(frame["url"]?.GetValue<string>()) is not { } url) throw Stale();
            return (loader, url);
        }

        public async Task<JsonObject> ReadAsync(JsonObject? anchor)
        {
            var document = await DocumentAsync();
            JsonNode? element;
            if (anchor == null)
                element = await EvaluateAsync(Pick);
            else
            {
                if (document.LoaderId != anchor["loaderId"]!.GetValue<string>() ||
                    document.Url != anchor["url"]!.GetValue<string>()) throw Stale();
                // A selector can match a replacement node. Resolve the original object only.
                element = (await CallAsync("DOM.resolveNode", new()
                {
                    ["backendNodeId"] = anchor["backendNodeId"]!.GetValue<int>(), ["executionContextId"] = world
                }))["object"];
            }
            if (element?["subtype"]?.GetValue<string>() != "node" ||
                element["objectId"]?.GetValue<string>() is not { } objectId)
                throw new InvalidOperationException("请在可见页面中选中文本或聚焦非敏感控件。");

            var inspection = await CallAsync("Runtime.callFunctionOn", new()
            {
                ["objectId"] = objectId, ["functionDeclaration"] = Inspect, ["returnByValue"] = true, ["silent"] = true
            });
            if (inspection["result"]?["value"] is not JsonObject state ||
                state["selector"]?.GetValue<string>() is not { Length: > 0 and <= 512 } selector)
                throw anchor == null ? new InvalidOperationException("请在可见页面中选中文本或聚焦非敏感控件。") : Stale();
            if (anchor != null && anchor["selector"]!.GetValue<string>() != selector) throw Stale();

            var node = (await CallAsync("DOM.describeNode", new() { ["objectId"] = objectId, ["depth"] = 0 }))["node"];
            if (node?["backendNodeId"]?.GetValue<int>() is not int nodeId || nodeId <= 0 ||
                (anchor != null && anchor["backendNodeId"]!.GetValue<int>() != nodeId)) throw Stale();
            var result = new JsonObject
            {
                ["source"] = "cdp", ["app"] = "Chromium", ["port"] = port, ["targetId"] = targetId,
                ["loaderId"] = document.LoaderId, ["backendNodeId"] = nodeId, ["url"] = document.Url,
                ["selector"] = selector, ["role"] = state["role"]!.GetValue<string>(),
                ["focused"] = state["focused"]!.GetValue<bool>(), ["enabled"] = state["enabled"]!.GetValue<bool>()
            };
            if (state["textSelected"]?.GetValue<bool>() == true) result["textSelected"] = true;
            if (state["sourceLocation"] is { } location) result["sourceLocation"] = location.DeepClone();
            // Even a partial AX response for an editor can contain its entire value.
            if (state["readAX"]?.GetValue<bool>() == true)
            {
                var tree = await CallAsync("Accessibility.getPartialAXTree", new()
                {
                    ["backendNodeId"] = nodeId, ["fetchRelatives"] = false
                });
                AddAccessibility(result, tree, nodeId, state["allowName"]?.GetValue<bool>() == true);
            }
            if (await DocumentAsync() != document) throw Stale();
            if (result.ToJsonString().Length > 4096) throw new InvalidDataException("网页对象过大。");
            return result;
        }

        private async Task<JsonObject> CallAsync(string method, JsonObject? parameters = null)
        {
            var request = new JsonObject { ["id"] = ++sequence, ["method"] = method, ["params"] = parameters ?? new() };
            await socket.SendAsync(Encoding.UTF8.GetBytes(request.ToJsonString()).AsMemory(), WebSocketMessageType.Text, true, token);
            while (true)
            {
                var length = 0;
                ValueWebSocketReceiveResult chunk;
                do
                {
                    if (length == buffer.Length) throw new InvalidDataException("CDP 响应过大。");
                    chunk = await socket.ReceiveAsync(buffer.AsMemory(length), token);
                    if (chunk.MessageType != WebSocketMessageType.Text) throw Stale();
                    length += chunk.Count;
                } while (!chunk.EndOfMessage);
                var message = JsonNode.Parse(buffer.AsSpan(0, length));
                if (message?["id"]?.GetValue<int>() != sequence) continue;
                if (message["result"] is not JsonObject result || result["exceptionDetails"] != null)
                    throw new InvalidOperationException($"CDP {method} 失败，请重新选取网页对象。");
                return result;
            }
        }
    }

    private static void AddAccessibility(JsonObject result, JsonObject tree, int nodeId, bool allowName)
    {
        var ax = tree["nodes"]?.AsArray().FirstOrDefault(n => n?["backendDOMNodeId"]?.GetValue<int>() == nodeId);
        if (ax == null || ax["ignored"]?.GetValue<bool>() == true) return;
        if (ax["role"]?["value"]?.GetValue<string>() is { Length: > 0 and <= 48 } role) result["role"] = role;
        if (allowName && ax["name"]?["value"]?.GetValue<string>() is { Length: > 0 and <= 120 } name &&
            !name.Contains('?') && !name.Any(char.IsControl)) result["name"] = name;
        if (ax["properties"] is not JsonArray properties) return;
        foreach (var property in properties)
        {
            var key = property?["name"]?.GetValue<string>();
            if (key is not ("checked" or "pressed" or "expanded" or "selected" or "disabled")) continue;
            var value = property?["value"]?["value"]?.ToString();
            if (value == "mixed") result[key] = value;
            else if (bool.TryParse(value, out var flag))
            {
                if (key == "disabled") result["enabled"] = !flag;
                else result[key] = flag;
            }
        }
    }

    // These fixed scripts run in an isolated world. No anchor data is interpolated.
    private const string Pick = """
        (() => {
          if (document.visibilityState !== 'visible') return null;
          const active = document.activeElement;
          if (active?.matches('input,textarea,select,iframe,frame')) return active;
          const selection = document.getSelection();
          if (selection?.rangeCount && !selection.isCollapsed) {
            const range = selection.getRangeAt(0);
            let node = range.commonAncestorContainer;
            if (node.nodeType === 1 && range.endOffset === range.startOffset + 1 &&
                range.startContainer === node && range.endContainer === node)
              node = node.childNodes[range.startOffset];
            return node.nodeType === 1 ? node : node.parentElement;
          }
          return active;
        })()
        """;

    private const string Inspect = """
        function() {
          const el = this;
          if (!el.isConnected || el.ownerDocument !== document || document.visibilityState !== 'visible' ||
              el.matches('html,body,iframe,frame,input[type=password i],input[type=hidden i]') ||
              el.shadowRoot?.activeElement || /password|one-time-code|cc-/i.test(el.autocomplete || '')) return null;
          const fields = 'input,textarea,select,option,[contenteditable],[role=textbox i],[role=searchbox i],[role=combobox i]';
          const editable = el.isContentEditable || !!el.closest(fields);
          const parts = [];
          for (let node = el; node && parts.length < 32; node = node.parentElement) {
            if (node === document.documentElement) { parts.unshift(':root'); break; }
            if (!editable && /^[A-Za-z_][\w-]{0,47}$/.test(node.id) &&
                document.querySelectorAll('#' + node.id).length === 1) {
              parts.unshift('#' + node.id);
              break;
            }
            let index = 1;
            for (let prev = node.previousElementSibling; prev; prev = prev.previousElementSibling) index++;
            parts.unshift(':nth-child(' + index + ')');
          }
          const selector = parts.join('>');
          if (selector.length > 512 || document.querySelector(selector) !== el) return null;
          const selection = document.getSelection();
          // AX names can embed input values via aria-labelledby or descendant controls.
          const data = { selector, role: el.localName.slice(0,48),
            readAX: !editable || el.matches('input[type=checkbox i],input[type=radio i]'),
            allowName: !editable && !el.hasAttribute('aria-labelledby') && !el.querySelector(fields + ',[aria-labelledby]'),
            textSelected: !editable && !!selection && !selection.isCollapsed && selection.containsNode(el, true),
            focused: el === document.activeElement, enabled: !el.matches(':disabled,[aria-disabled=true]') };
          const file = el.getAttribute('data-source-file');
          const line = el.getAttribute('data-source-line');
          const mark = el.getAttribute('data-v-inspector') || el.getAttribute('data-source') || el.getAttribute('data-source-location');
          const match = mark?.length <= 340 && /^(.+?):(\d{1,8})(?::\d{1,8})?$/.exec(mark);
          const path = file || match?.[1];
          const row = file ? line : match?.[2];
          if (path?.length <= 320 && /^(?:[a-z]:)?[\p{L}\p{N}_ .@/\\-]+\.[\w-]+$/iu.test(path) &&
              /^[1-9]\d{0,7}$/.test(row)) data.sourceLocation = {file: path, line: Number(row)};
          return data;
        }
        """;
}
