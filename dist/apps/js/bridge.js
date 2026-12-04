/* ==========================================================================
   bridge.js —— 页面与 WinForms 宿主之间的 RPC 通道
   --------------------------------------------------------------------------
   协议（见 Web/BridgeProtocol.vb）：

     页面 → 宿主：{ type:'request', id, command, payload:<json string> }
     宿主 → 页面：{ type:'reply',   id, payload:<json string> }        // { ok, data, error }
     宿主 → 页面：{ type:'event',   event, payload:<json string> }

   payload 一律是 JSON 字符串，避免对象嵌套时的二次转义。
   ========================================================================== */

(function () {
    'use strict';

    const host = window.chrome && window.chrome.webview ? window.chrome.webview : null;

    const pending = new Map();
    const handlers = new Map();

    let seq = 0;
    let ready = false;

    /** 单次命令的默认超时：LLM 命令本身不阻塞，这个超时只防宿主无响应。 */
    const DEFAULT_TIMEOUT_MS = 120000;

    function nextId() {
        seq += 1;
        return 'r' + seq;
    }

    function parsePayload(text) {
        if (text === null || text === undefined || text === '') {
            return {};
        }
        if (typeof text === 'object') {
            return text;
        }
        try {
            return JSON.parse(text);
        } catch (err) {
            return { raw: String(text) };
        }
    }

    function dispatch(name, payload) {
        const list = handlers.get(name);
        if (list) {
            list.slice().forEach(function (fn) {
                try {
                    fn(payload);
                } catch (err) {
                    console.error('[bridge] handler for "' + name + '" failed', err);
                }
            });
        }

        const any = handlers.get('*');
        if (any) {
            any.slice().forEach(function (fn) {
                try {
                    fn(name, payload);
                } catch (err) {
                    console.error('[bridge] wildcard handler failed', err);
                }
            });
        }
    }

    function onHostMessage(event) {
        const message = event.data;

        if (!message || typeof message !== 'object') {
            return;
        }

        if (message.type === 'reply') {
            const entry = pending.get(message.id);
            if (!entry) {
                return;
            }

            pending.delete(message.id);
            clearTimeout(entry.timer);

            const result = parsePayload(message.payload);

            if (result && result.ok) {
                entry.resolve(result.data === undefined ? null : result.data);
            } else {
                const error = new Error((result && result.error) || 'host command failed');
                error.command = entry.command;
                entry.reject(error);
            }
            return;
        }

        if (message.type === 'event') {
            dispatch(message.event, parsePayload(message.payload));
            return;
        }

        // 兼容旧格式 { type, payload }（WebView2CommandChannel）
        if (message.type) {
            dispatch(message.type, message.payload);
        }
    }

    if (host) {
        host.addEventListener('message', onHostMessage);
        ready = true;
    } else {
        console.warn('[bridge] chrome.webview is not available —— 页面以独立模式运行，无法调用宿主命令');
    }

    /**
     * 调用一条宿主命令。
     * @param {string} command 例如 'session.send'
     * @param {object} [payload] 任意可 JSON 序列化的对象
     * @param {{timeoutMs?:number}} [options]
     * @returns {Promise<any>} 解析成 reply 中的 data
     */
    function call(command, payload, options) {
        const opts = options || {};

        if (!host) {
            return Promise.reject(new Error('宿主未连接：请通过 HarnessDev.exe 打开工作台'));
        }

        return new Promise(function (resolve, reject) {
            const id = nextId();
            const timeoutMs = opts.timeoutMs || DEFAULT_TIMEOUT_MS;

            const timer = setTimeout(function () {
                pending.delete(id);
                const error = new Error('host did not answer "' + command + '" within ' + timeoutMs + ' ms');
                error.command = command;
                reject(error);
            }, timeoutMs);

            pending.set(id, { resolve: resolve, reject: reject, timer: timer, command: command });

            try {
                host.postMessage({
                    type: 'request',
                    id: id,
                    command: command,
                    payload: JSON.stringify(payload === undefined ? {} : payload)
                });
            } catch (err) {
                pending.delete(id);
                clearTimeout(timer);
                reject(err);
            }
        });
    }

    /** 订阅宿主推送的事件；name = '*' 时接收全部事件。 */
    function on(name, handler) {
        if (typeof handler !== 'function') {
            return function () {};
        }

        if (!handlers.has(name)) {
            handlers.set(name, []);
        }

        handlers.get(name).push(handler);

        return function off() {
            const list = handlers.get(name);
            if (!list) {
                return;
            }
            const index = list.indexOf(handler);
            if (index >= 0) {
                list.splice(index, 1);
            }
        };
    }

    window.HarnessBridge = {
        call: call,
        on: on,
        isReady: function () { return ready; }
    };
})();
