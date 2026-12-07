/* ==========================================================================
   dom.js —— 极简 DOM 工具与格式化函数
   ========================================================================== */

(function () {
    'use strict';

    /**
     * 创建元素。
     * el('div', { class: 'a', text: 'x', onclick: fn }, [child1, child2])
     */
    function el(tag, attrs, children) {
        const node = document.createElement(tag);
        const options = attrs || {};

        Object.keys(options).forEach(function (key) {
            const value = options[key];

            if (value === undefined || value === null || value === false) {
                return;
            }

            if (key === 'class') {
                node.className = value;
            } else if (key === 'text') {
                node.textContent = value;
            } else if (key === 'html') {
                node.innerHTML = value;
            } else if (key === 'dataset') {
                Object.keys(value).forEach(function (k) { node.dataset[k] = value[k]; });
            } else if (key === 'style' && typeof value === 'object') {
                Object.assign(node.style, value);
            } else if (key.slice(0, 2) === 'on' && typeof value === 'function') {
                node.addEventListener(key.slice(2).toLowerCase(), value);
            } else if (value === true) {
                node.setAttribute(key, '');
            } else {
                node.setAttribute(key, value);
            }
        });

        appendChildren(node, children);

        return node;
    }

    function appendChildren(node, children) {
        if (children === undefined || children === null) {
            return;
        }

        const list = Array.isArray(children) ? children : [children];

        list.forEach(function (child) {
            if (child === undefined || child === null || child === false) {
                return;
            }

            if (Array.isArray(child)) {
                appendChildren(node, child);
                return;
            }

            node.appendChild(typeof child === 'string' || typeof child === 'number'
                ? document.createTextNode(String(child))
                : child);
        });
    }

    function clear(node) {
        if (!node) {
            return node;
        }

        while (node.firstChild) {
            node.removeChild(node.firstChild);
        }

        return node;
    }

    function escapeHtml(text) {
        return String(text === undefined || text === null ? '' : text)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function pad(value) {
        return value < 10 ? '0' + value : String(value);
    }

    /** ISO 时间 → 本地 HH:MM。 */
    function fmtTime(iso) {
        if (!iso) {
            return '';
        }

        const date = new Date(iso);

        if (isNaN(date.getTime())) {
            return String(iso);
        }

        return pad(date.getHours()) + ':' + pad(date.getMinutes());
    }

    /** ISO 时间 → 相对描述（刚刚 / 3 分钟前 / 昨天 14:20）。 */
    function fmtRelative(iso) {
        if (!iso) {
            return '';
        }

        const date = new Date(iso);

        if (isNaN(date.getTime())) {
            return String(iso);
        }

        const diff = Date.now() - date.getTime();
        const minute = 60000;
        const hour = 60 * minute;
        const day = 24 * hour;

        if (diff >= 0 && diff < minute) {
            return '刚刚';
        }
        if (diff >= 0 && diff < hour) {
            return Math.floor(diff / minute) + ' 分钟前';
        }
        if (diff >= 0 && diff < day) {
            return Math.floor(diff / hour) + ' 小时前';
        }
        if (diff >= 0 && diff < 7 * day) {
            return Math.floor(diff / day) + ' 天前';
        }

        return (date.getMonth() + 1) + '月' + date.getDate() + '日 ' + pad(date.getHours()) + ':' + pad(date.getMinutes());
    }

    function fmtDuration(ms) {
        if (ms === undefined || ms === null || isNaN(ms)) {
            return '—';
        }

        if (ms < 1000) {
            return Math.round(ms) + ' ms';
        }
        if (ms < 60000) {
            return (ms / 1000).toFixed(ms < 10000 ? 2 : 1) + ' s';
        }

        const minutes = Math.floor(ms / 60000);
        const seconds = Math.round((ms % 60000) / 1000);

        return minutes + 'm ' + seconds + 's';
    }

    function fmtBytes(bytes) {
        if (bytes === undefined || bytes === null || isNaN(bytes)) {
            return '—';
        }

        if (bytes < 1024) {
            return bytes + ' B';
        }
        if (bytes < 1024 * 1024) {
            return (bytes / 1024).toFixed(1) + ' KB';
        }

        return (bytes / (1024 * 1024)).toFixed(1) + ' MB';
    }

    function fmtNumber(value) {
        if (value === undefined || value === null || isNaN(value)) {
            return '0';
        }

        return Number(value).toLocaleString('zh-CN');
    }

    function debounce(fn, wait) {
        let timer = null;

        return function () {
            const args = arguments;
            const self = this;

            clearTimeout(timer);
            timer = setTimeout(function () { fn.apply(self, args); }, wait || 120);
        };
    }

    function truncate(text, limit) {
        const value = String(text === undefined || text === null ? '' : text);

        if (value.length <= limit) {
            return value;
        }

        return value.slice(0, limit) + ' …';
    }

    /** 摘要若干行中的第一行非空内容。 */
    function firstLine(text) {
        const value = String(text === undefined || text === null ? '' : text).trim();
        const index = value.search(/[\r\n]/);

        return index < 0 ? value : value.slice(0, index);
    }

    /** 简易确认框（原生，语义明确；工作台内的破坏性操作都走这里）。 */
    function confirmAction(message) {
        return window.confirm(message);
    }

    function promptText(message, initial) {
        const value = window.prompt(message, initial || '');

        return value === null ? null : value.trim();
    }

    /**
     * 复制文本到系统剪贴板。
     * 优先用异步 Clipboard API（页面是 https://harness.local，属于安全上下文），
     * 失败时回退到隐藏 textarea + execCommand，兼容 WebView2 的权限差异。
     * 返回 Promise<Boolean>。
     */
    function copyText(text) {
        const value = String(text === undefined || text === null ? '' : text);

        if (navigator.clipboard && navigator.clipboard.writeText) {
            return navigator.clipboard.writeText(value)
                .then(function () { return true; })
                .catch(function () { return legacyCopy(value); });
        }

        return Promise.resolve(legacyCopy(value));
    }

    function legacyCopy(value) {
        try {
            const area = document.createElement('textarea');

            area.value = value;
            area.setAttribute('readonly', '');
            area.style.position = 'fixed';
            area.style.top = '-1000px';
            area.style.opacity = '0';

            document.body.appendChild(area);
            area.select();

            const ok = document.execCommand('copy');

            document.body.removeChild(area);

            return ok;
        } catch (error) {
            return false;
        }
    }

    window.HarnessDom = {
        el: el,
        clear: clear,
        escapeHtml: escapeHtml,
        fmtTime: fmtTime,
        fmtRelative: fmtRelative,
        fmtDuration: fmtDuration,
        fmtBytes: fmtBytes,
        fmtNumber: fmtNumber,
        debounce: debounce,
        truncate: truncate,
        firstLine: firstLine,
        confirm: confirmAction,
        prompt: promptText,
        copyText: copyText
    };
})();
