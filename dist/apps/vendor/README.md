# 第三方文档渲染库

这里存放只在**打开对应格式时**才被加载的前端库（`js/preview/vendor.js` 动态注入
`<script>` / `<link>`）。页面启动时不会请求它们，所以不会拖慢首屏。

| 目录 | 库 | 版本 | 用途 | 许可证 | 来源 |
| --- | --- | --- | --- | --- | --- |
| `docx/` | [docx-preview](https://github.com/VolodymyrBaydalka/docxjs) (`docx-preview.min.js`) | 0.4.1 | 把 `.docx` 渲染成分页版面（字体、段落、表格、页眉页脚、图片） | Apache-2.0 | npm `docx-preview@0.4.1` |
| `excel-preview/` | [@js-preview/excel](https://github.com/501351981/vue-office) (`js-preview-excel.umd.js` + `js-preview-excel.css`) | 1.7.14 | 把 `.xlsx / .xlsm` 渲染成可滚动的表格网格（内置 x-spreadsheet / exceljs） | MIT（vue-office） | npm `@js-preview/excel@1.7.14` |
| `pptx/` | [pptx-preview](https://github.com/501351981/pptx-preview) (`pptx-preview.umd.js`) | 1.0.7 | 把 `.pptx` 渲染成幻灯片（形状、文字、图片、图表） | npm 包可免费使用（含商用），源码不公开 | npm `pptx-preview@1.0.7` |
| `jszip/` | [JSZip](https://stuk.github.io/jszip/) (`jszip.min.js`) | 3.10.2 | `docx-preview` 的外部依赖，用于解 OOXML 包 | MIT | npm `jszip@3.10.2` |
| `xlsx/` | [SheetJS CE](https://sheetjs.com/) (`xlsx.full.min.js`) | 0.18.5 | 旧版 `.xls` 与 `.ods` 的兜底表格（新格式已交给 excel-preview） | Apache-2.0 | npm `xlsx@0.18.5` |

重新获取（不引入 `package.json`、不参与构建）：

```bash
mkdir -p /tmp/vendor && cd /tmp/vendor
npm pack docx-preview@0.4.1 @js-preview/excel@1.7.14 pptx-preview@1.0.7 jszip@3.10.2 xlsx@0.18.5
# 解包后按上表拷回对应文件与 LICENSE
```

注意：

- `docx-preview` 依赖全局 `JSZip`，所以预览 Word 前必须先把 `jszip/jszip.min.js` 载入。
- `@js-preview/excel` 需要它自己的样式表 `js-preview-excel.css`，否则网格布局会错位。
- `pptx-preview` 的 npm 包允许自用与商用，但源码不公开、不得反编译再发布；本目录只放官方 npm 产物。
- PDF 没有引入 PDF.js：WebView2（Edge）内置的 PDF 查看器由 Chromium 提供，保真度更高、
  体积为零，页面只需用 `<iframe src="/__file/....pdf">` 打开。若某台机器禁用了内置查看器，
  预览面板会提示改用系统程序打开。
