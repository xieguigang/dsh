/* ==========================================================================
   git.js —— Git 仓库视图：分支概览 + 提交历史 + 单次提交详情
   --------------------------------------------------------------------------
   数据全部由宿主通过 `git.status` / `git.log` / `git.commit` 提供，
   页面只负责展示：第一次进入视图时自动加载，选择提交时按需读取详情。
   所有 git 调用都由宿主的只读进程执行，这里不接触命令行。
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;

    const ui = {
        workspace: null,
        status: null,
        log: null,
        loading: false,
        error: null,
        selected: null,
        detail: null,
        detailLoading: false,
        detailError: null,
        diffPath: null,
        diff: null,
        diffLoading: false,
        diffError: null
    };

    let loadToken = 0;
    let diffToken = 0;

    /** 单次 diff 最多渲染多少行。 */
    const MAX_DIFF_LINES = 4000;

    // ==================================================================
    // 数据
    // ==================================================================

    function resetFor(workspace) {
        loadToken += 1;
        diffToken += 1;
        ui.workspace = workspace;
        ui.status = null;
        ui.log = null;
        ui.loading = false;
        ui.error = null;
        ui.selected = null;
        ui.detail = null;
        ui.detailLoading = false;
        ui.detailError = null;
        ui.diffPath = null;
        ui.diff = null;
        ui.diffLoading = false;
        ui.diffError = null;
    }

    /** 工作区变化时丢弃旧数据；新工作区在进入视图时自动加载。 */
    function syncWorkspace(state) {
        const path = (state.workspace || {}).path || null;

        if (ui.workspace !== path) {
            resetFor(path);

            if (path) {
                ensureLoaded();
            }
        }

        return path;
    }

    function ensureLoaded() {
        if (ui.loading) {
            return;
        }

        const token = loadToken + 1;

        loadToken = token;
        ui.loading = true;
        ui.error = null;

        window.Harness.call('git.status').then(function (status) {
            if (token !== loadToken) {
                return null;
            }

            ui.status = status || { repo: false };

            if (!ui.status.repo) {
                ui.loading = false;
                window.Harness.render();
                return null;
            }

            return window.Harness.call('git.log', { limit: 200 });
        }).then(function (log) {
            if (token !== loadToken || !log) {
                return null;
            }

            if (log.error) {
                ui.loading = false;
                ui.error = log.error;
                window.Harness.render();
                return null;
            }

            ui.log = log;
            ui.loading = false;

            const commits = log.commits || [];

            if (commits.length === 0) {
                window.Harness.render();
                return null;
            }

            return loadDetail(commits[0].hash);
        }).catch(function (error) {
            if (token !== loadToken) {
                return;
            }

            ui.loading = false;
            ui.error = (error && error.message) || String(error);
            window.Harness.render();
        });
    }

    function loadDetail(hash) {
        diffToken += 1;
        ui.selected = hash;
        ui.detail = null;
        ui.detailLoading = true;
        ui.detailError = null;
        ui.diffPath = null;
        ui.diff = null;
        ui.diffLoading = false;
        ui.diffError = null;

        window.Harness.render();

        return window.Harness.call('git.commit', { hash: hash }).then(function (detail) {
            if (ui.selected !== hash) {
                return;
            }

            if (detail && detail.error) {
                ui.detail = null;
                ui.detailLoading = false;
                ui.detailError = detail.error;
                window.Harness.render();
                return;
            }

            ui.detail = detail || null;
            ui.detailLoading = false;
            window.Harness.render();
        }).catch(function (error) {
            if (ui.selected !== hash) {
                return;
            }

            ui.detailLoading = false;
            ui.detailError = (error && error.message) || String(error);
            window.Harness.render();
        });
    }

    function selectCommit(hash) {
        if (ui.selected === hash) {
            return;
        }

        loadDetail(hash);
    }

    /** 点击文件行：读取这次提交对该文件的 diff 并在主区展示。 */
    function showDiff(path) {
        if (!ui.selected || !path) {
            return;
        }

        if (ui.diffPath === path && (ui.diffLoading || ui.diff)) {
            return;
        }

        const token = diffToken + 1;

        diffToken = token;
        ui.diffPath = path;
        ui.diff = null;
        ui.diffError = null;
        ui.diffLoading = true;

        window.Harness.render();

        window.Harness.call('git.diff', { hash: ui.selected, path: path }).then(function (diff) {
            if (token !== diffToken || ui.diffPath !== path) {
                return;
            }

            if (diff && diff.error) {
                ui.diffError = diff.error;
                ui.diffLoading = false;
                window.Harness.render();
                return;
            }

            ui.diff = diff || null;
            ui.diffLoading = false;
            window.Harness.render();
        }).catch(function (error) {
            if (token !== diffToken || ui.diffPath !== path) {
                return;
            }

            ui.diffError = (error && error.message) || String(error);
            ui.diffLoading = false;
            window.Harness.render();
        });
    }

    function backToDetail() {
        diffToken += 1;
        ui.diffPath = null;
        ui.diff = null;
        ui.diffLoading = false;
        ui.diffError = null;
        window.Harness.render();
    }

    /** 跨视图跳转：在文件浏览器里打开这个文件的最新内容。 */
    function openInFiles(path) {
        const files = window.HarnessViews.files;

        if (files && files.openFile) {
            files.openFile(path);
            return;
        }

        window.Harness.toast('文件视图暂不可用', 'error');
    }

    function reload() {
        const path = (window.Harness.state.workspace || {}).path || null;

        resetFor(path);

        if (path) {
            ensureLoaded();
        }

        window.Harness.render();
    }

    // ==================================================================
    // 侧边栏
    // ==================================================================

    function renderSidebar(state, host) {
        D.clear(host);

        host.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: 'Git' }),
            el('div', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button', title: '重新读取仓库状态与提交历史',
                    onclick: function () { reload(); }
                }, ['⟳'])
            ])
        ]));

        const content = el('div', { class: 'sidebar-content' });

        host.appendChild(content);

        const workspace = syncWorkspace(state);

        if (!workspace) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '打开一个工作区后，这里会显示它的 Git 提交历史。' }));
            return;
        }

        if (ui.loading || (ui.log === null && !ui.error)) {
            content.appendChild(el('p', {
                class: 'sidebar-note',
                text: '正在读取 Git 仓库…'
            }));

            return;
        }

        if (ui.error) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '读取失败：' + ui.error }));
            content.appendChild(el('p', { class: 'sidebar-note faint', text: '点右上角的刷新可以重试。' }));
            return;
        }

        if (ui.status && !ui.status.repo) {
            content.appendChild(el('p', {
                class: 'sidebar-note',
                text: ui.status.error || '这个工作区不是 Git 仓库。'
            }));
            return;
        }

        appendSummary(content);
        appendHistory(content);
    }

    function appendSummary(content) {
        const status = ui.status || {};

        content.appendChild(el('div', { class: 'git-summary' }, [
            el('div', { class: 'git-branch' }, [
                el('span', { class: 'git-branch-icon', text: '⎇' }),
                el('span', { class: 'mono', text: status.branch || '(unknown)' })
            ]),
            el('div', { class: 'git-summary-meta' }, [
                status.upstream ? el('span', { class: 'faint mono', text: status.upstream }) : null,
                (status.ahead || 0) > 0 ? el('span', { class: 'chip chip-accent', text: '↑' + status.ahead }) : null,
                (status.behind || 0) > 0 ? el('span', { class: 'chip chip-warn', text: '↓' + status.behind }) : null,
                (status.changeCount || 0) > 0
                    ? el('span', { class: 'chip chip-warn', text: status.changeCount + ' 个未提交变更' })
                    : el('span', { class: 'chip chip-ok', text: '工作区干净' })
            ])
        ]));

        if (status.root && status.root !== ui.workspace) {
            content.appendChild(el('p', {
                class: 'sidebar-note faint mono wrap', title: status.root, text: status.root
            }));
        }
    }

    function appendHistory(content) {
        const commits = (ui.log && ui.log.commits) || [];

        content.appendChild(el('div', {
            class: 'sidebar-header', style: { paddingTop: '10px' }
        }, [
            el('span', { text: '提交历史 · ' + commits.length + (ui.log && ui.log.truncated ? '+' : '') })
        ]));

        if (commits.length === 0) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '这个仓库还没有任何提交。' }));
            return;
        }

        commits.forEach(function (commit) {
            content.appendChild(commitRow(commit, commit.hash === ui.selected));
        });
    }

    function commitRow(commit, active) {
        const refs = String(commit.refs || '').trim();

        return el('div', {
            class: 'list-item git-commit' + (active ? ' active' : ''),
            title: commit.hash + (refs ? '\n' + refs : ''),
            onclick: function () { selectCommit(commit.hash); }
        }, [
            el('div', { class: 'list-item-main' }, [
                el('span', { class: 'list-item-title', text: commit.subject || '(没有提交说明)' }),
                el('span', { class: 'git-hash mono', text: commit.short || String(commit.hash || '').slice(0, 7) })
            ]),
            el('div', { class: 'list-item-meta' }, [
                el('span', { text: commit.author || '未知作者' }),
                el('span', { text: '· ' + D.fmtRelative(commit.date) })
            ]),
            refs ? el('div', { class: 'git-refs' }, refs.split(',').map(function (ref) {
                return el('span', { class: 'git-ref', text: ref.trim() });
            })) : null
        ]);
    }

    // ==================================================================
    // 主编辑区
    // ==================================================================

    function renderEditor(state, host) {
        D.clear(host);

        const workspace = syncWorkspace(state);

        if (!workspace) {
            host.appendChild(emptyState('先打开一个工作区', '工作区打开后，切换到 Git 视图会自动读取仓库的提交历史。'));
            return;
        }

        if (ui.error) {
            host.appendChild(emptyState('读取 Git 仓库失败', ui.error));
            return;
        }

        if (ui.loading || (ui.log === null && ui.status && ui.status.repo)) {
            host.appendChild(emptyState('正在读取 Git 仓库…', '第一次进入这个视图时会自动加载分支与提交历史。'));
            return;
        }

        if (!ui.status || !ui.status.repo) {
            host.appendChild(emptyState(
                '这个工作区不是 Git 仓库',
                ui.status && ui.status.error
                    ? ui.status.error
                    : '在这个目录执行 git init 之后，回到这里点右上角的刷新即可看到提交历史。'));
            return;
        }

        if (!ui.selected) {
            host.appendChild(emptyState(
                '选择左侧的提交',
                ui.status && ui.status.changeCount > 0
                    ? '当前工作区有 ' + ui.status.changeCount + ' 个未提交的变更。'
                    : '点击任意一次提交，这里会显示作者、时间、说明与变更文件。'));
            return;
        }

        if (ui.diffPath) {
            host.appendChild(renderDiffView(ui.diffPath));
            return;
        }

        host.appendChild(renderDetail(ui.selected));
    }

    function renderDetail(hash) {
        const detail = ui.detail && ui.detail.hash === hash ? ui.detail : null;
        const short = (detail && detail.short) || String(hash || '').slice(0, 7);

        const header = el('div', { class: 'view-header' }, [
            el('div', { class: 'view-title' }, [
                el('h1', { class: 'mono', text: short }),
                el('span', { class: 'sub', text: (detail && detail.subject) || '' })
            ]),
            el('div', { class: 'view-actions' }, [
                el('button', {
                    class: 'btn btn-sm btn-outline', text: '复制哈希',
                    onclick: function () {
                        D.copyText(hash).then(function (ok) {
                            window.Harness.toast(ok ? '提交哈希已复制' : '复制失败', ok ? 'ok' : 'error');
                        });
                    }
                }),
                el('button', {
                    class: 'btn btn-sm btn-outline', text: '刷新',
                    onclick: function () { loadDetail(hash); }
                })
            ])
        ]);

        const body = el('div', { class: 'scroll-area' });

        if (ui.detailLoading || !detail) {
            body.appendChild(el('p', {
                class: 'preview-note',
                text: ui.detailError ? '读取失败：' + ui.detailError : '正在读取提交详情…'
            }));

            return el('div', { class: 'editor-body' }, [header, body]);
        }

        body.appendChild(el('div', { class: 'git-detail' }, [
            el('dl', { class: 'kv' }, [
                el('dt', { text: '提交' }),
                el('dd', { class: 'mono', text: detail.hash || hash }),
                el('dt', { text: '作者' }),
                el('dd', { text: (detail.author || '未知') + (detail.email ? ' <' + detail.email + '>' : '') }),
                el('dt', { text: '时间' }),
                el('dd', { text: formatDate(detail.date) }),
                el('dt', { text: '父提交' }),
                el('dd', { class: 'mono' }, parentList(detail))
            ]),
            el('pre', { class: 'git-message', text: (detail.message || '').trim() || '(没有提交说明)' }),
            filesTable(detail)
        ]));

        return el('div', { class: 'editor-body' }, [header, body]);
    }

    /** 单个文件的 diff 视图：头部保留提交信息，正文是着色的 unified diff。 */
    function renderDiffView(path) {
        const diff = ui.diff && ui.diff.path === path ? ui.diff : null;
        const file = findFile(ui.detail, path);
        const missing = diff && diff.exists === false;

        const headSub = [];

        if (ui.detail && ui.detail.short) {
            headSub.push(ui.detail.short);
        }

        if (file) {
            headSub.push('+' + (file.additions || 0) + ' −' + (file.deletions || 0));
        }

        const header = el('div', { class: 'view-header' }, [
            el('div', { class: 'view-title' }, [
                el('h1', { class: 'mono', text: path }),
                el('span', { class: 'sub', text: headSub.join(' · ') })
            ]),
            el('div', { class: 'view-actions' }, [
                el('button', {
                    class: 'btn btn-sm', text: '返回提交详情',
                    onclick: function () { backToDetail(); }
                }),
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    text: '在文件浏览器中打开',
                    title: missing
                        ? '这个文件在最新提交中已经不存在'
                        : '打开工作区里这个文件的最新内容',
                    disabled: missing,
                    onclick: function () { openInFiles(path); }
                })
            ])
        ]);

        const body = el('div', { class: 'scroll-area' });

        if (ui.diffLoading || (!diff && !ui.diffError)) {
            body.appendChild(el('p', {
                class: 'preview-note',
                text: '正在读取 ' + path + ' 的差异…'
            }));
        } else if (ui.diffError) {
            body.appendChild(el('p', { class: 'preview-note', text: '读取失败：' + ui.diffError }));
        } else {
            body.appendChild(renderDiffBody(diff, path));
        }

        return el('div', { class: 'editor-body' }, [header, body]);
    }

    function renderDiffBody(diff, path) {
        const text = String((diff && diff.diff) || '').replace(/\r\n/g, '\n');

        if (diff && diff.binary) {
            return el('p', {
                class: 'preview-note',
                text: '二进制文件：git 只记录了「内容已变更」，没有逐行差异可展示。'
            });
        }

        if (!text.trim()) {
            return el('p', {
                class: 'preview-note',
                text: '这次提交没有修改 ' + path + ' 的内容（可能是重命名或仅文件模式变化）。'
            });
        }

        const lines = text.split('\n');

        while (lines.length > 0 && lines[lines.length - 1] === '') {
            lines.pop();
        }

        const shown = lines.slice(0, MAX_DIFF_LINES);
        const pre = el('pre', { class: 'diff-body' });

        shown.forEach(function (line) {
            pre.appendChild(el('span', {
                class: 'diff-line ' + diffClass(line),
                text: line.length > 0 ? line : ' '
            }));
        });

        const wrap = el('div', { class: 'diff-view' }, [pre]);

        if (lines.length > shown.length) {
            wrap.appendChild(el('p', {
                class: 'preview-note',
                text: '只显示前 ' + MAX_DIFF_LINES + ' 行，共 ' + lines.length + ' 行。'
            }));
        }

        return wrap;
    }

    function diffClass(line) {
        if (line.startsWith('@@')) {
            return 'diff-hunk';
        }

        if (line.startsWith('+++') || line.startsWith('---')) {
            return 'diff-file';
        }

        if (line.startsWith('diff --git') || line.startsWith('index ') ||
            line.startsWith('new file') || line.startsWith('deleted file') ||
            line.startsWith('similarity ') || line.startsWith('rename ') ||
            line.startsWith('old mode') || line.startsWith('new mode') ||
            line.startsWith('Binary files')) {
            return 'diff-meta';
        }

        if (line.startsWith('+')) {
            return 'diff-add';
        }

        if (line.startsWith('-')) {
            return 'diff-del';
        }

        if (line.startsWith('\\')) {
            return 'diff-note';
        }

        return 'diff-context';
    }

    function findFile(detail, path) {
        const files = (detail && detail.files) || [];

        for (let i = 0; i < files.length; i++) {
            if (files[i].path === path) {
                return files[i];
            }
        }

        return null;
    }

    function parentList(detail) {
        const parents = detail.parents || [];

        if (parents.length === 0) {
            return [el('span', { class: 'faint', text: '（根提交）' })];
        }

        return parents.map(function (parent) {
            return el('span', { class: 'git-parent mono', text: String(parent).slice(0, 7) });
        });
    }

    function filesTable(detail) {
        const files = detail.files || [];

        if (files.length === 0) {
            return el('p', { class: 'muted', text: '这次提交没有文件变更（可能是合并或空提交）。' });
        }

        const rows = files.map(function (file) {
            return el('tr', {
                class: 'git-file-row' + (ui.diffPath === file.path ? ' active' : ''),
                title: '点击查看这次提交对 ' + file.path + ' 的改动',
                onclick: function () { showDiff(file.path); }
            }, [
                el('td', { class: 'mono wrap' }, [
                    el('span', {
                        class: 'git-file-link',
                        title: '在文件浏览器中查看最新内容',
                        onclick: function (event) {
                            event.stopPropagation();
                            openInFiles(file.path);
                        }
                    }, [file.path])
                ]),
                el('td', { class: 'num', text: file.binary ? '—' : '+' + (file.additions || 0) }),
                el('td', { class: 'num', text: file.binary ? '—' : '−' + (file.deletions || 0) })
            ]);
        });

        const table = el('table', { class: 'grid git-files' }, [
            el('thead', {}, [
                el('tr', {}, [
                    el('th', { text: '文件' }),
                    el('th', { class: 'num', text: '增加' }),
                    el('th', { class: 'num', text: '删除' })
                ])
            ]),
            el('tbody', {}, rows)
        ]);

        return el('div', {}, [
            el('p', {
                class: 'muted git-file-summary',
                text: files.length + ' 个文件 · +' + (detail.additions || 0) + ' −' + (detail.deletions || 0)
            }),
            el('p', {
                class: 'muted git-file-hint',
                text: '点击文件行查看这次提交的差异；点击文件路径在文件浏览器中打开最新内容。'
            }),
            el('div', { class: 'table-wrap' }, [table])
        ]);
    }

    function formatDate(iso) {
        if (!iso) {
            return '—';
        }

        const date = new Date(iso);

        if (isNaN(date.getTime())) {
            return String(iso);
        }

        return date.toLocaleString('zh-CN', {
            year: 'numeric', month: '2-digit', day: '2-digit',
            hour: '2-digit', minute: '2-digit'
        });
    }

    function emptyState(title, hint) {
        return el('div', { class: 'empty-state' }, [
            el('div', { class: 'empty-icon' }, ['⎇']),
            el('h2', { text: title }),
            el('p', { class: 'muted', text: hint })
        ]);
    }

    // ==================================================================
    // 事件
    // ==================================================================

    function handleEvent(name) {
        if (name !== 'workspace.changed') {
            return false;
        }

        ui.log = null;
        ui.selected = null;
        ui.detail = null;

        if (window.Harness.state.view === 'git') {
            reload();
        }

        return true;
    }

    // ==================================================================

    window.HarnessViews = window.HarnessViews || {};
    window.HarnessViews.git = {
        renderSidebar: renderSidebar,
        renderEditor: renderEditor,
        handleEvent: handleEvent
    };
})();
