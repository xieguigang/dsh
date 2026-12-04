/* ==========================================================================
   skills.js —— 技能管理：全局插件目录的扫描、详情、导入、启停、删除
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const MD = window.HarnessMarkdown;
    const el = D.el;

    let query = '';
    let detail = null;
    let loadingDetail = false;

    // ==================================================================
    // 侧边栏
    // ==================================================================

    function renderSidebar(state, host) {
        D.clear(host);

        const skills = (state.skills || []).filter(function (skill) {
            if (!query) {
                return true;
            }

            const haystack = (skill.name + ' ' + (skill.description || '') + ' ' + (skill.tags || []).join(' ')).toLowerCase();

            return haystack.indexOf(query.toLowerCase()) >= 0;
        });

        host.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: '技能 / Skills' }),
            el('span', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button', title: '重新扫描技能目录',
                    onclick: function () { refreshSkills(); }
                }, [el('span', { text: '⟳' })]),
                el('button', {
                    class: 'icon-button', title: '从文件夹导入技能',
                    onclick: function () { importSkill(); }
                }, [el('span', { text: '＋' })])
            ])
        ]));

        const search = el('div', { class: 'search-box' }, [
            el('input', {
                type: 'search',
                placeholder: '搜索技能…',
                value: query,
                oninput: function (event) {
                    query = event.target.value;
                    window.Harness.renderSidebar();
                }
            })
        ]);

        host.appendChild(search);

        const content = el('div', { class: 'sidebar-content' });

        if (skills.length === 0) {
            content.appendChild(el('p', {
                class: 'sidebar-note',
                text: query ? '没有匹配的技能。' : '还没有安装技能。技能是工作台唯一的能力来源。'
            }));
        }

        skills.forEach(function (skill) {
            const active = detail && detail.name === skill.name;

            content.appendChild(el('div', {
                class: 'list-item' + (active ? ' active' : ''),
                title: skill.description || skill.name,
                onclick: function () { loadDetail(skill.name); }
            }, [
                el('div', { class: 'list-item-main' }, [
                    el('span', { class: 'list-item-title', text: skill.name }),
                    skill.enabled ? null : el('span', { class: 'chip chip-warn', text: '已禁用' })
                ]),
                el('div', { class: 'list-item-meta' }, [
                    el('span', { text: 'v' + (skill.version || '1.0.0') }),
                    el('span', { text: '· ' + (skill.scriptCount || 0) + ' 脚本' }),
                    skill.sharedPackage ? el('span', { text: '· 共享包' }) : null
                ])
            ]));
        });

        host.appendChild(content);

        host.appendChild(el('div', { class: 'sidebar-note' }, [
            el('div', { class: 'mono wrap', text: (state.app && state.app.skillsRoot) || '' }),
            el('div', {
                class: 'status-item clickable', style: { marginTop: '4px' }, text: '打开技能目录',
                onclick: function () {
                    window.Harness.call('skill.open-folder', {}).catch(window.Harness.fail);
                }
            })
        ]));
    }

    // ==================================================================
    // 主编辑区
    // ==================================================================

    function renderEditor(state, host) {
        D.clear(host);

        if (loadingDetail) {
            host.appendChild(el('div', { class: 'empty-state' }, [
                el('div', { class: 'typings' }, [el('span', { class: 'pulse' }), el('span', { text: '正在加载技能详情…' })])
            ]));
            return;
        }

        if (!detail) {
            host.appendChild(emptyState(state));
            return;
        }

        const view = el('div', { class: 'editor-body' });

        const hero = el('div', { class: 'skill-hero' }, [
            el('div', {}, [
                el('h1', { text: detail.name }),
                el('p', { text: detail.description || '（这个技能没有写描述）' }),
                el('div', { class: 'tag-row' }, (detail.tags || []).map(function (tag) {
                    return el('span', { class: 'tag', text: tag });
                }))
            ]),
            el('div', { class: 'view-actions' }, [
                el('label', { class: 'switch', title: '启用 / 禁用这个技能' }, [
                    el('input', {
                        type: 'checkbox',
                        checked: detail.enabled,
                        onchange: function (event) { toggleSkill(detail.name, event.target.checked); }
                    }),
                    el('span', { class: 'track' }),
                    el('span', { text: detail.enabled ? '已启用' : '已禁用' })
                ]),
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    onclick: function () { openFolder(detail.name); }
                }, ['打开目录']),
                el('button', {
                    class: 'btn btn-sm btn-danger',
                    onclick: function () { deleteSkill(detail.name); }
                }, ['删除'])
            ])
        ]);

        view.appendChild(hero);

        const scroll = el('div', { class: 'scroll-area' });
        const pad = el('div', { class: 'pane-pad' });

        if (detail.loadError) {
            pad.appendChild(el('div', { class: 'chip chip-err', style: { marginBottom: '10px' }, text: '加载问题：' + detail.loadError }));
        }

        const info = el('dl', { class: 'definition-list' }, [
            el('dt', { text: '版本' }), el('dd', { text: detail.version || '1.0.0' }),
            el('dt', { text: '作者' }), el('dd', { text: detail.author || '—' }),
            el('dt', { text: '目录' }), el('dd', { class: 'mono wrap', text: detail.folder || '—' }),
            el('dt', { text: '更新时间' }), el('dd', { text: detail.updatedAt ? D.fmtRelative(detail.updatedAt) : '—' }),
            el('dt', { text: '类型' }), el('dd', { text: detail.sharedPackage ? '共享支持包（不作为独立技能参与路由）' : '可独立调用的技能' })
        ]);

        pad.appendChild(el('div', { class: 'section-title' }, [el('span', { text: '基本信息' })]));
        pad.appendChild(info);

        ['executionFlow', 'inputSpec', 'outputSpec', 'constraints'].forEach(function (key) {
            const title = {
                executionFlow: '执行流程',
                inputSpec: '输入规范',
                outputSpec: '输出规范',
                constraints: '约束与注意事项'
            }[key];

            if (detail[key]) {
                pad.appendChild(el('div', { class: 'section-title', style: { marginTop: '18px' } }, [el('span', { text: title })]));
                pad.appendChild(el('div', { class: 'markdown', html: MD.render(detail[key]) }));
            }
        });

        pad.appendChild(el('div', { class: 'section-title', style: { marginTop: '18px' } }, [
            el('span', { text: '资源文件 (' + (detail.resources || []).length + ')' })
        ]));

        if ((detail.resources || []).length === 0) {
            pad.appendChild(el('p', { class: 'muted', text: '这个技能没有附带资源文件。' }));
        } else {
            const table = el('table', { class: 'grid' }, [
                el('thead', {}, [
                    el('tr', {}, [
                        el('th', { text: '路径' }),
                        el('th', { text: '类型' }),
                        el('th', { text: '大小' })
                    ])
                ])
            ]);

            const tbody = el('tbody', {});

            detail.resources.forEach(function (res) {
                tbody.appendChild(el('tr', {}, [
                    el('td', { class: 'mono wrap', text: res.relativePath }),
                    el('td', {}, [el('span', { class: 'chip', text: res.kind })]),
                    el('td', { class: 'num', text: D.fmtBytes(res.sizeBytes) })
                ]));
            });

            table.appendChild(tbody);
            pad.appendChild(el('div', { class: 'table-wrap' }, [table]));
        }

        if ((detail.alwaysLoad || []).length > 0) {
            pad.appendChild(el('div', { class: 'section-title', style: { marginTop: '18px' } }, [
                el('span', { text: 'manifest always_load' })
            ]));
            pad.appendChild(el('div', { class: 'inline-hint', text: detail.alwaysLoad.join(' · ') }));
        }

        if (detail.body) {
            pad.appendChild(el('div', { class: 'section-title', style: { marginTop: '18px' } }, [
                el('span', { text: 'SKILL.md 正文' })
            ]));

            const details = el('details', { class: 'think' }, [
                el('summary', { text: '展开查看完整正文' }),
                el('div', { class: 'pane-pad markdown', html: MD.render(detail.body) })
            ]);

            pad.appendChild(details);
        }

        scroll.appendChild(pad);
        view.appendChild(scroll);
        host.appendChild(view);
    }

    function emptyState(state) {
        const count = (state.skills || []).length;

        return el('div', { class: 'empty-state' }, [
            el('div', { class: 'empty-icon' }, [
                el('svg', { viewBox: '0 0 24 24', width: '44', height: '44' }, [
                    el('path', {
                        d: 'M12 3l2.6 5.3 5.9.9-4.3 4.1 1 5.8L12 16.3 6.8 19.1l1-5.8L3.5 9.2l5.9-.9z',
                        fill: 'none', stroke: 'currentColor', 'stroke-width': '1.2', 'stroke-linejoin': 'round'
                    })
                ])
            ]),
            el('h2', { text: count > 0 ? '选择一个技能查看详情' : '还没有安装技能' }),
            el('p', {
                class: 'muted',
                text: '工作台没有任何内置工具：模型能做什么，完全取决于 %LOCALAPPDATA%\\HarnessDev\\skills 下安装了哪些技能包。'
            }),
            el('div', { class: 'form-actions' }, [
                el('button', {
                    class: 'btn btn-primary',
                    onclick: function () { importSkill(); }
                }, ['导入技能文件夹…']),
                el('button', {
                    class: 'btn btn-outline',
                    onclick: function () { refreshSkills(); }
                }, ['重新扫描'])
            ]),
            el('p', {
                class: 'inline-hint',
                text: '技能包结构：一个文件夹 + 其中的 SKILL.md（YAML front matter 需要 name / description），可选 manifest.yaml、scripts/、references/、assets/。'
            })
        ]);
    }

    // ==================================================================
    // 操作
    // ==================================================================

    function loadDetail(name) {
        const H = window.Harness;

        loadingDetail = true;
        H.render();

        H.call('skill.detail', { name: name })
            .then(function (data) {
                detail = data;
                loadingDetail = false;
                H.render();
            })
            .catch(function (error) {
                loadingDetail = false;
                detail = null;
                H.fail(error);
                H.render();
            });
    }

    function refreshSkills() {
        const H = window.Harness;

        H.call('skill.refresh', {})
            .then(function () {
                H.toast('已重新扫描技能目录', 'ok');

                if (detail) {
                    return H.call('skill.detail', { name: detail.name })
                        .then(function (data) { detail = data; })
                        .catch(function () { detail = null; });
                }

                return null;
            })
            .then(function () { return H.refresh(); })
            .catch(H.fail);
    }

    function importSkill() {
        const H = window.Harness;

        H.call('skill.browse', {})
            .then(function (picked) {
                if (!picked || picked.cancelled || !picked.path) {
                    return null;
                }

                return H.call('skill.import', { path: picked.path }).then(function (result) {
                    H.toast('已导入技能：' + result.name, 'ok');

                    return H.call('skill.detail', { name: result.name }).then(function (data) {
                        detail = data;
                    });
                });
            })
            .then(function () { return H.refresh(); })
            .catch(H.fail);
    }

    function toggleSkill(name, enabled) {
        const H = window.Harness;

        H.call('skill.enable', { name: name, enabled: enabled })
            .then(function () {
                H.toast(enabled ? '技能已启用' : '技能已禁用（不再进入系统提示词）', 'ok');

                return H.call('skill.detail', { name: name }).then(function (data) { detail = data; });
            })
            .then(function () { return H.refresh(); })
            .catch(H.fail);
    }

    function deleteSkill(name) {
        const H = window.Harness;

        if (!D.confirm('删除技能「' + name + '」？\n目录会被移动到技能根目录下的 .trash，可手动恢复。')) {
            return;
        }

        H.call('skill.delete', { name: name })
            .then(function () {
                detail = null;
                H.toast('技能已删除', 'ok');

                return H.refresh();
            })
            .catch(H.fail);
    }

    function openFolder(name) {
        window.Harness.call('skill.open-folder', { name: name || '' }).catch(window.Harness.fail);
    }

    window.HarnessViews = window.HarnessViews || {};
    window.HarnessViews.skills = {
        renderSidebar: renderSidebar,
        renderEditor: renderEditor,
        handleEvent: function () { return false; },
        select: loadDetail
    };
})();
