# workspace-inventory — 使用说明

这是一个演示技能，用来验证 Harness Agent 工作台的技能链路：

```
list_skills
  → load_skill(workspace-inventory)
    → execute_skill_script(workspace-inventory, scripts/inventory.ps1)
      → 工具调用日志写入 <workspace>\.harness\toolcalls\<runId>\tool-calls.json
```

## 为什么脚本是 PowerShell

Windows 上 PowerShell 一定存在，不需要额外装 Python 或 Node。工作台会按扩展名
（`.ps1`）选择解释器，并以 `-NoProfile -ExecutionPolicy Bypass` 运行。

## 参数

| 参数 | 作用 | 默认 |
| --- | --- | --- |
| `-Path` | 要统计的绝对路径 | `%HARNESS_WORKSPACE%` |
| `-Top` | 列出多少个最大的文件 | `10` |

## 输出片段示例

```
Workspace: F:\data\demo
Files: 42   Size: 12.4 MB

.md      9      182.1 KB
.csv     12     11.7 MB
.ps1     3      6.2 KB

```json
{"totalFiles":42,"totalBytes":13002342,"byExtension":[...],"largest":[...]}
```
```

## 排查

- 如果工具结果是 `permission denied`，说明当前沙盒档位是「只读」，或者用户在弹窗里拒绝了。
- 如果返回 `exitCode != 0`，看 `stderr`：常见原因是 `-Path` 指向了一个不存在的目录。
