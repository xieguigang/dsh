/* ==========================================================================
   files.js —— 工作区文件浏览器：懒加载目录树 + 本轮产物 + 文件预览入口
   --------------------------------------------------------------------------
   宿主只提供两件事：`workspace.tree` 逐层列目录、`/__file/<相对路径>` 下发字节。
   本视图负责树/产物的展示与交互，具体格式的渲染交给 js/preview/preview.js。
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;

    /** 视图私有的 UI 状态：不进入全局 state，切走再切回不丢。 */
    const ui = {
        panel: 'files',        // files | artifacts
        query: '',
        selected: null,        // 当前预览的文件条目
        expanded: new Set(),   // 展开的目录（相对路径）
        children: new Map(),   // 相对路径 -> { entries, truncated, loading }
        artifacts: null,       // { sessionId, turns[] }
        artifactsLoading: false,
        previewKey: null,
        previewNode: null
    };

    let lastWorkspace = null;

    const refreshSearch = D.debounce(function () { refreshSidebar(); }, 160);

    // ==================================================================
    // 侧栏
    // ==================================================================

    function renderSidebar(state, host) {
        D.clear(host);

        const workspace = state.workspace || {};

        if (lastWorkspace !== (workspace.path || '')) {
            lastWorkspace = workspace.path || '';
            ui.expanded.clear();
            ui.children.clear();
            ui.artifacts = null;
            ui.selected = null;
            ui.previewKey = null;
            ui.previewNode = null;
            ui.query = '';
        }

        if (!workspace.path || !workspace.exists) {
            host.appendChild(el('div', { class: 'sidebar-note', text: '还没有打开工作区' }));
            host.appendChild(el('div', { class: 'sidebar-content' }, [
                el('p', { class: 'sidebar-note', text: '先在标题栏选择或打开一个文件夹，这里会列出它的内容。' })
            ]));
            return;
        }

        host.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { class: 'sidebar-header-title', text: '工作区文件' }),
            el('div', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button', title: '重新加载目录树',
                    onclick: function () { reloadTree(); }
                }, ['⟳'])
            ])
        ]));

        host.appendChild(el('div', { class: 'filter-bar' }, [
            chip('文件', ui.panel === 'files', function () {
                ui.panel = 'files';
                refreshSidebar();
            }),
            chip('本轮产物', ui.panel === 'artifacts', function () {
                ui.panel = 'artifacts';
                refreshSidebar();
                if (!ui.artifacts && !ui.artifactsLoading) loadArtifacts();
            })
        ]));

        if (ui.panel === 'files') {
            appendFilePanel(host);
        } else {
            appendArtifactPanel(host);
        }
    }

    function appendFilePanel(host) {
        host.appendChild(el('div', { class: 'search-box' }, [
            el('input', {
                type: 'search', id: 'filesSearch', placeholder: '搜索已展开的文件…', value: ui.query,
                oninput: function (event) {
                    ui.query = event.target.value;
                    refreshSearch();
                }
            })
        ]));

        const content = el('div', { class: 'sidebar-content' });

        if (ui.query) {
            appendSearchResults(content, ui.query);
        } else {
            content.appendChild(el('div', {
                class: 'tree-root mono wrap',
                title: lastWorkspace,
                text: baseName(lastWorkspace) || lastWorkspace
            }));
            appendLevel(content, '', 0);
        }

        host.appendChild(content);
    }

    function appendLevel(host, relative, depth) {
        const node = ui.children.get(relative);

        if (!node) {
            ensureChildren(relative);
            host.appendChild(el('div', {
                class: 'tree-hint', style: { paddingLeft: (depth * 14 + 18) + 'px' }, text: '正在加载…'
            }));
            return;
        }

        if (node.loading) {
            host.appendChild(el('div', {
                class: 'tree-hint', style: { paddingLeft: (depth * 14 + 18) + 'px' }, text: '正在加载…'
            }));
            return;
        }

        node.entries.forEach(function (entry) {
            host.appendChild(treeRow(entry, depth));

            if (entry.isDir && ui.expanded.has(entry.path)) {
                appendLevel(host, entry.path, depth + 1);
            }
        });

        if (node.truncated) {
            host.appendChild(el('div', {
                class: 'tree-hint', style: { paddingLeft: (depth * 14 + 18) + 'px' },
                text: '条目过多，只显示前 ' + node.entries.length + ' 项'
            }));
        }

        if (node.entries.length === 0) {
            host.appendChild(el('div', {
                class: 'tree-hint', style: { paddingLeft: (depth * 14 + 18) + 'px' }, text: '（空文件夹）'
            }));
        }
    }

    function treeRow(entry, depth) {
        const expanded = entry.isDir && ui.expanded.has(entry.path);
        const active = ui.selected && ui.selected.path === entry.path;

        return el('div', {
            class: 'tree-row' + (active ? ' active' : ''),
            title: entry.path,
            style: { paddingLeft: (depth * 14 + 6) + 'px' },
            onclick: function () { activate(entry); }
        }, [
            el('span', { class: 'tree-chevron', text: entry.isDir ? (expanded ? '▾' : '▸') : '' }),
            treeIcon(entry),
            el('span', { class: 'tree-name', text: entry.name }),
            el('span', { class: 'tree-meta', text: entry.isDir ? '' : D.fmtBytes(entry.size || 0) })
        ]);
    }

    function appendSearchResults(host, query) {
        const needle = query.toLowerCase();
        const seen = new Set();
        const rows = [];

        ui.children.forEach(function (node) {
            node.entries.forEach(function (entry) {
                if (rows.length >= 200 || seen.has(entry.path)) {
                    return;
                }

                if (entry.path.toLowerCase().indexOf(needle) < 0) {
                    return;
                }

                seen.add(entry.path);
                rows.push(entry);
            });
        });

        if (rows.length === 0) {
            host.appendChild(el('p', { class: 'sidebar-note', text: '已展开的目录里没有匹配项；先展开更多文件夹再搜索。' }));
            return;
        }

        rows.sort(function (a, b) { return a.path < b.path ? -1 : a.path > b.path ? 1 : 0; });

        rows.forEach(function (entry) {
            host.appendChild(el('div', {
                class: 'tree-row' + (ui.selected && ui.selected.path === entry.path ? ' active' : ''),
                title: entry.path,
                style: { paddingLeft: '6px' },
                onclick: function () { activate(entry); }
            }, [
                treeIcon(entry),
                el('span', { class: 'tree-name', text: entry.path })
            ]));
        });
    }

    // ==================================================================
    // 本轮产物
    // ==================================================================

    function appendArtifactPanel(host) {
        const content = el('div', { class: 'sidebar-content' });
        host.appendChild(content);

        if (ui.artifactsLoading) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '正在读取产物记录…' }));
            return;
        }

        if (!ui.artifacts) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '正在读取产物记录…' }));
            loadArtifacts();
            return;
        }

        const turns = (ui.artifacts.turns || []).slice().reverse();

        if (turns.length === 0) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '还没有记录到文件变更。' }));
            content.appendChild(el('p', {
                class: 'sidebar-note faint',
                text: '每个回合结束后会比对工作区快照，把新增、修改、删除的文件记在这里。'
            }));
            return;
        }

        turns.forEach(function (turn) {
            const added = turn.added || [];
            const modified = turn.modified || [];
            const deleted = turn.deleted || [];

            content.appendChild(el('div', { class: 'artifact-turn' }, [
                el('div', { class: 'artifact-head' }, [
                    el('span', { class: 'artifact-turn-label', text: '第 ' + turn.turn + ' 轮' }),
                    el('span', { class: 'artifact-counts' }, [
                        countChip('+', added.length, 'ok'),
                        countChip('~', modified.length, 'warn'),
                        countChip('-', deleted.length, 'err')
                    ]),
                    el('span', { class: 'artifact-time', text: D.fmtTime(turn.at) })
                ]),
                el('div', { class: 'artifact-files' }, [].concat(
                    added.map(function (file) { return artifactRow(file, '+', 'ok'); }),
                    modified.map(function (file) { return artifactRow(file, '~', 'warn'); }),
                    deleted.map(function (file) { return artifactRow(file, '-', 'err'); })
                ))
            ]));
        });
    }

    function countChip(sign, count, kind) {
        return el('span', {
            class: 'chip chip-' + kind + (count ? '' : ' faint'),
            text: sign + count
        });
    }

    function artifactRow(file, sign, kind) {
        return el('div', {
            class: 'artifact-file',
            title: file.path,
            onclick: function () { openArtifact(file, sign); }
        }, [
            el('span', { class: 'artifact-sign ' + kind, text: sign }),
            el('span', { class: 'artifact-path mono wrap', text: file.path }),
            el('span', { class: 'tree-meta', text: D.fmtBytes(file.size || 0) })
        ]);
    }

    function openArtifact(file, sign) {
        if (sign === '-') {
            window.Harness.toast('这一轮删除的文件无法预览', 'error');
            return;
        }

        ui.selected = {
            name: baseName(file.path),
            path: file.path,
            isDir: false,
            size: file.size || 0,
            modifiedAt: '',
            ext: extOf(file.path)
        };
        ui.previewKey = null;
        ui.previewNode = null;
        ui.panel = 'files';
        window.Harness.render();
    }

    /** 从其它视图打开一个文件：设置选中项并切到文件视图。 */
    function openFile(path) {
        if (!path) {
            return false;
        }

        ui.selected = {
            name: baseName(path),
            path: path,
            isDir: false,
            size: 0,
            modifiedAt: '',
            ext: extOf(path)
        };
        ui.previewKey = null;
        ui.previewNode = null;
        ui.panel = 'files';

        if (window.Harness.state.view === 'files') {
            window.Harness.render();
        } else {
            window.Harness.switchView('files');
        }

        return true;
    }

    function loadArtifacts() {
        if (ui.artifactsLoading) {
            return;
        }

        ui.artifactsLoading = true;
        refreshSidebar();

        window.Harness.call('workspace.artifacts', {}).then(function (data) {
            ui.artifacts = data || { turns: [] };
            ui.artifactsLoading = false;
            refreshSidebar();
        }).catch(function (error) {
            ui.artifactsLoading = false;
            window.Harness.fail(error);
        });
    }

    // ==================================================================
    // 编辑区
    // ==================================================================

    function renderEditor(state, host) {
        D.clear(host);

        const workspace = state.workspace || {};

        if (!workspace.path || !workspace.exists) {
            host.appendChild(emptyState('没有打开工作区', '先在标题栏打开一个文件夹，然后就能在这里浏览与预览其中的文件。'));
            return;
        }

        if (!ui.selected) {
            host.appendChild(emptyState('选择左侧的文件', '支持预览 markdown、文本与代码、JSON、CSV、HTML、图片、PDF、Excel、Word 与 PowerPoint；未登记的扩展名会按内容自动识别，文本直接查看，二进制可切换到十六进制视图。'));
            return;
        }

        const entry = ui.selected;
        const view = el('div', { class: 'editor-body' });

        view.appendChild(el('div', { class: 'view-header' }, [
            el('div', { class: 'view-title' }, [
                el('h1', { text: entry.name }),
                el('span', { class: 'sub mono wrap', text: entry.path })
            ]),
            el('div', { class: 'view-actions' }, [
                el('span', { class: 'muted', text: D.fmtBytes(entry.size || 0) }),
                el('button', {
                    class: 'btn btn-sm', text: '用系统程序打开',
                    title: '交给 Windows 默认程序处理这个文件',
                    onclick: function () { openExternal(entry); }
                }),
                el('button', {
                    class: 'btn btn-sm', text: '重新预览',
                    onclick: function () {
                        ui.previewKey = null;
                        ui.previewNode = null;
                        window.Harness.render();
                    }
                })
            ])
        ]));

        const body = el('div', { class: 'preview-body' });
        const key = entry.path + '|' + (entry.size || 0) + '|' + (entry.modifiedAt || '');

        if (ui.previewKey !== key || !ui.previewNode) {
            ui.previewNode = el('div', { class: 'preview-inner' });

            // 先进 DOM 再渲染：Office 预览库要在初始化时量容器宽度
            body.appendChild(ui.previewNode);
            ui.previewKey = key;
            window.HarnessPreview.open(ui.previewNode, entry);
        } else {
            body.appendChild(ui.previewNode);
        }

        view.appendChild(body);
        host.appendChild(view);
    }

    function emptyState(title, hint) {
        return el('div', { class: 'editor-body' }, [
            el('div', { class: 'empty-state' }, [
                el('div', { class: 'empty-icon' }, ['⌸']),
                el('h2', { text: title }),
                el('p', { class: 'muted', text: hint })
            ])
        ]);
    }

    // ==================================================================
    // 交互
    // ==================================================================

    function activate(entry) {
        if (entry.isDir) {
            if (ui.expanded.has(entry.path)) {
                ui.expanded.delete(entry.path);
            } else {
                ui.expanded.add(entry.path);
                ensureChildren(entry.path);
            }

            refreshSidebar();
            return;
        }

        ui.selected = entry;
        ui.previewKey = null;
        ui.previewNode = null;
        window.Harness.render();
    }

    function ensureChildren(relative) {
        if (ui.children.has(relative)) {
            return;
        }

        ui.children.set(relative, { entries: [], truncated: false, loading: true });

        window.Harness.call('workspace.tree', { path: relative }).then(function (data) {
            ui.children.set(relative, {
                entries: (data && data.entries) || [],
                truncated: !!(data && data.truncated),
                loading: false
            });
            refreshSidebar();
        }).catch(function (error) {
            ui.children.delete(relative);
            ui.expanded.delete(relative);
            window.Harness.fail(error);
        });
    }

    function reloadTree() {
        ui.children.clear();
        ui.previewKey = null;
        ui.previewNode = null;
        refreshSidebar();
        ensureChildren('');
        window.Harness.render();
    }

    function openExternal(entry) {
        window.Harness.call('workspace.open-external', { path: entry.path })
            .catch(window.Harness.fail);
    }

    function refreshSidebar() {
        if (window.Harness.state.view !== 'files') {
            return;
        }

        const active = document.activeElement;
        const focused = !!active && active.id === 'filesSearch';
        const caret = focused ? active.selectionStart : 0;

        window.Harness.renderSidebar();

        if (focused) {
            const input = document.getElementById('filesSearch');

            if (input) {
                input.focus();

                try {
                    input.setSelectionRange(caret, caret);
                } catch (error) {
                }
            }
        }
    }

    // ==================================================================
    // 事件
    // ==================================================================

    function handleEvent(name, payload) {
        if (name !== 'workspace.changed') {
            return false;
        }

        ui.artifacts = null;

        if (payload) {
            const added = (payload.added || []).length;
            const modified = (payload.modified || []).length;

            if (added > 0) {
                window.Harness.toast('本轮新增 ' + added + ' 个文件，见「本轮产物」', 'ok');
            } else if (modified > 0) {
                window.Harness.toast('本轮修改 ' + modified + ' 个文件', 'ok');
            }
        }

        if (window.Harness.state.view === 'files') {
            if (ui.panel === 'artifacts') {
                loadArtifacts();
            } else {
                window.Harness.render();
            }
        }

        return true;
    }

    // ==================================================================
    // 小工具
    // ==================================================================

    function chip(text, active, onclick) {
        return el('button', {
            class: 'filter-chip' + (active ? ' active' : ''),
            text: text,
            onclick: onclick
        });
    }

    function baseName(path) {
        if (!path) {
            return '';
        }

        const parts = String(path).split(/[\\/]/).filter(Boolean);

        return parts.length > 0 ? parts[parts.length - 1] : path;
    }

    function extOf(path) {
        const name = baseName(path);
        const index = name.lastIndexOf('.');

        return index > 0 ? name.substring(index).toLowerCase() : '';
    }

    /** 目录统一用素材图标；文件用宿主从 Windows 文件关联里取出的图标。 */
    const FOLDER_ICON_URL = '/assets/icons8-file-explorer-new-96.png';

    function treeIcon(entry) {
        if (entry.isDir) {
            return el('img', {
                class: 'tree-icon',
                src: FOLDER_ICON_URL,
                alt: '',
                draggable: 'false'
            });
        }

        const ext = (entry.ext || extOf(entry.name) || '').replace('.', '').toLowerCase();

        return el('img', {
            class: 'tree-icon',
            src: '/__fileicon/' + encodeURIComponent(ext || 'file'),
            alt: '',
            draggable: 'false',
            onerror: function () {
                // 取不到系统图标时保留占位宽度，避免行内文字跳动
                this.style.visibility = 'hidden';
            }
        });
    }

    // ==================================================================

    window.HarnessViews = window.HarnessViews || {};
    window.HarnessViews.files = {
        renderSidebar: renderSidebar,
        renderEditor: renderEditor,
        handleEvent: handleEvent,
        openFile: openFile
    };
})();
