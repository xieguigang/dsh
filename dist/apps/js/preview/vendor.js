/* ==========================================================================
   vendor.js —— 第三方预览库的按需加载
   --------------------------------------------------------------------------
   页面本身零第三方依赖：只有真正打开 xlsx / docx / pptx 时，才把对应的
   UMD 库插进 <head>。同一个 URL 只会加载一次，失败后允许重试。
   ========================================================================== */

(function () {
    'use strict';

    const pending = new Map();
    const styles = new Map();

    /** 把 <script> 插进文档并等它执行完；重复调用返回同一个 Promise。 */
    function loadScript(url) {
        if (pending.has(url)) {
            return pending.get(url);
        }

        const promise = new Promise(function (resolve, reject) {
            const script = document.createElement('script');

            script.src = url;
            script.async = true;
            script.onload = function () { resolve(url); };
            script.onerror = function () {
                pending.delete(url);
                reject(new Error('无法加载预览库 ' + url));
            };

            document.head.appendChild(script);
        });

        pending.set(url, promise);

        return promise;
    }

    /** 把 <link rel=stylesheet> 插进文档并等它加载完。 */
    function loadStyle(url) {
        if (styles.has(url)) {
            return styles.get(url);
        }

        const promise = new Promise(function (resolve, reject) {
            const link = document.createElement('link');

            link.rel = 'stylesheet';
            link.href = url;
            link.onload = function () { resolve(url); };
            link.onerror = function () {
                styles.delete(url);
                reject(new Error('无法加载渲染样式 ' + url));
            };

            document.head.appendChild(link);
        });

        styles.set(url, promise);

        return promise;
    }

    window.HarnessPreviewVendor = {
        loadScript: loadScript,
        loadStyle: loadStyle,

        xlsx: './vendor/xlsx/xlsx.full.min.js',
        jszip: './vendor/jszip/jszip.min.js',
        docx: './vendor/docx/docx-preview.min.js',
        excelPreview: './vendor/excel-preview/js-preview-excel.umd.js',
        excelStyle: './vendor/excel-preview/js-preview-excel.css',
        pptx: './vendor/pptx/pptx-preview.umd.js'
    };
})();
