# -*- coding: utf-8 -*-
"""
把 XAML 里的中文属性值替换成 {DynamicResource L.Xxx}。

用法：
    "E:/python/python.exe" _i18n/apply-xaml.py           # 改写
    "E:/python/python.exe" _i18n/apply-xaml.py --dry     # 只看会改什么

只改这五种属性：Text / Content / ToolTip / Header / Title。
值不含中文的一律不碰（"CPU"、"1% Low"、"PerfOverlay" 这些本来就跨语言通用）。

脚本会打印所有**含中文但字典里没有**的属性值 —— 那就是漏掉的文案，
按提示补进 strings.py 再重跑本脚本即可。
"""

import io
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)

from strings import STRINGS  # noqa: E402

# 全局：中文值 -> key（同一中文值只允许一个 key，重复的用文件级映射覆盖）
GLOBAL = {}
AMBIGUOUS = {}
for key, zh, en in STRINGS:
    if zh in GLOBAL and GLOBAL[zh] != 'L.' + key:
        AMBIGUOUS.setdefault(zh, [GLOBAL[zh]]).append('L.' + key)
    GLOBAL[zh] = 'L.' + key

# 文件级覆盖：同一个中文串在不同窗口要指向不同的键
PER_FILE = {
    'Views/SettingsWindow.xaml': {
        '版本与更新': 'L.AboutBtn',   # 底栏按钮，英文用短的 About 免得挤爆右列
    },
    'Views/AboutWindow.xaml': {
        '版本与更新': 'L.VersionUpdates',
        '关闭': 'L.Close',
        'CPU 温度': 'L.CpuTempTitle',
    },
    'Views/DriverPromptWindow.xaml': {
        '关闭': 'L.Close',
        'CPU 温度': 'L.CpuTempTitle',
        '取消': 'L.Cancel',
        '完成': 'L.Done',
        '下载并安装': 'L.DrvInstallBtn',
    },
    'Views/OverlayWindow.xaml': {
        '控制面板': 'L.CtxSettings',
        '隐藏浮窗': 'L.CtxHide',
        '退出': 'L.CtxExit',
    },
}

ATTRS = ('Text', 'Content', 'ToolTip', 'Header', 'Title')
PAT = re.compile(r'\b(' + '|'.join(ATTRS) + r')="([^"]*)"')
CJK = re.compile(r'[\u4e00-\u9fff]')


def unesc(s):
    return (s.replace('&#10;', '\n').replace('&#x0a;', '\n')
             .replace('&lt;', '<').replace('&gt;', '>').replace('&amp;', '&'))


def process(rel, dry):
    path = os.path.join(ROOT, rel.replace('/', os.sep))
    if not os.path.exists(path):
        print('  ! 缺文件: ' + rel)
        return 0, []

    with io.open(path, 'r', encoding='utf-8-sig') as f:
        src = f.read()

    overrides = PER_FILE.get(rel, {})
    hits = [0]
    missed = []

    def repl(m):
        attr, raw = m.group(1), m.group(2)
        val = unesc(raw)
        if not CJK.search(val):
            return m.group(0)
        key = overrides.get(val) or GLOBAL.get(val)
        if key is None:
            if val not in missed:
                missed.append(val)
            return m.group(0)
        hits[0] += 1
        return '%s="{DynamicResource %s}"' % (attr, key)

    out = PAT.sub(repl, src)

    if hits[0] and not dry:
        with io.open(path, 'w', encoding='utf-8-sig', newline='') as f:
            f.write(out)

    print('  %-32s %3d 处' % (rel, hits[0]))
    return hits[0], missed


def main():
    dry = '--dry' in sys.argv
    files = ['Views/SettingsWindow.xaml', 'Views/AboutWindow.xaml',
             'Views/DriverPromptWindow.xaml', 'Views/OverlayWindow.xaml']

    total, all_missed = 0, []
    for rel in files:
        n, missed = process(rel, dry)
        total += n
        for v in missed:
            if v not in all_missed:
                all_missed.append(v)

    print('\n合计替换 %d 处%s' % (total, '（dry run，未写盘）' if dry else ''))

    if all_missed:
        print('\n以下含中文的属性值字典里没有对应键，需要补进 strings.py：')
        for v in all_missed:
            print('  · ' + v.replace('\n', '\\n'))
        return 1

    print('没有漏网的中文属性值。')
    return 0


if __name__ == '__main__':
    sys.exit(main())
