"""重新生成 C# 后端内置的拼音反查索引。

用法（需要 pypinyin，仅此一次性工具用）：
    python -m pip install pypinyin
    python archive/python-legacy/tools/gen_pinyin_index.py

产物：spike/csharp-webview2/NovelCrawler.Backend/Resources/pinyin_index.json
该文件以 EmbeddedResource 打进 NovelCrawler.Backend.dll，运行期不需要 Python。

什么时候要重跑：在 ALIAS_MAP（本目录 ../novel/fuzzy.py）中新增了含**全新汉字**的书名/别名时。
只加英文键或只改已有名的组合方式不需要重跑（旧名的索引仍在）。
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

LEGACY_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(LEGACY_ROOT))

from novel.fuzzy import ALIAS_MAP, is_chinese  # noqa: E402
from pypinyin import lazy_pinyin  # noqa: E402

OUT = REPO_ROOT / 'spike/csharp-webview2/NovelCrawler.Backend/Resources/pinyin_index.json'


def main() -> int:
    index: dict[str, list[str]] = {}
    for _key, (cn, aliases) in ALIAS_MAP.items():
        for name in [cn, *aliases]:
            if not is_chinese(name):
                continue
            py = ''.join(lazy_pinyin(name))
            if py:
                index.setdefault(py, []).append(name)

    OUT.parent.mkdir(parents=True, exist_ok=True)
    with OUT.open('w', encoding='utf-8', newline='\n') as fh:
        fh.write(json.dumps(index, ensure_ascii=False, indent=2))
        fh.write('\n')
    print(f'写入 {OUT}（{len(index)} 条）')
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
