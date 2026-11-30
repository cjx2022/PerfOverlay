# -*- coding: utf-8 -*-
"""
从 strings.py 生成两份语言字典。

用法：
    "E:/python/python.exe" _i18n/gen.py
    "E:/python/python.exe" _i18n/gen.py --check    # 只校验两边键是否一致

生成：
    Themes/Lang.zh.xaml
    Themes/Lang.en.xaml
"""

import io
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)

from strings import STRINGS  # noqa: E402

HEAD = (
    '<!-- 本文件由 _i18n/gen.py 从 _i18n/strings.py 生成，不要手改。 -->\n'
    '<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"\n'
    '                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"\n'
    '                    xmlns:sys="clr-namespace:System;assembly=mscorlib">\n\n'
)
TAIL = '</ResourceDictionary>\n'


def esc(s):
    """XML 转义。先把换行换成字符实体，再整体转义 —— 顺序反了会把实体里的 & 二次转义。"""
    s = s.replace('\r\n', '\n').replace('\r', '\n')
    s = s.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')
    s = s.replace('\n', '&#x0a;')
    return s


def build(index):
    out = [HEAD]
    for key, zh, en in STRINGS:
        val = zh if index == 1 else en
        out.append('    <sys:String x:Key="L.%s">%s</sys:String>\n' % (key, esc(val)))
    out.append('\n')
    out.append(TAIL)
    return ''.join(out)


def main():
    # 键唯一性 & 完整性
    keys = [k for k, _, _ in STRINGS]
    dup = sorted({k for k in keys if keys.count(k) > 1})
    if dup:
        print('DUPLICATE KEYS: ' + ', '.join(dup))
        return 1

    empty = [k for k, zh, en in STRINGS if not zh.strip() or not en.strip()]
    if empty:
        print('EMPTY VALUES: ' + ', '.join(empty))
        return 1

    if '--check' in sys.argv:
        print('keys=%d  duplicate=0  empty=0' % len(keys))
        return 0

    for name, idx in (('Lang.zh.xaml', 1), ('Lang.en.xaml', 2)):
        path = os.path.join(ROOT, 'Themes', name)
        data = build(idx).encode('utf-8')
        with open(path, 'wb') as f:
            f.write(data)
        print('%-16s %6d B  %d keys' % (name, len(data), len(keys)))

    return 0


if __name__ == '__main__':
    sys.exit(main())
