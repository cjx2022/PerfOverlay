## v1.1.0

**浮窗横排 / 竖排切换**

外观卡片「文字描边」右侧新增「横排 / 竖排」按钮，一点即切。竖排时每项指标各占一行，长标签与短标签的数值列会对齐成一条直线，适合竖着摆在屏幕侧边。

**多显示器**

浮窗可以拖到任意一块屏，并记住最后一次落在哪块屏上，重启后回到原位。拔掉副屏时会自动回落到主屏，不会跑到看不见的地方。采集目标不变，仍是前台游戏。

**过阈值自动变红**

内置阈值：CPU / GPU 温度 ≥ 80°C、显存 / 内存 ≥ 90%。超过时只有那一项的数值转红，回到阈值内自动恢复原色；读不到值的项（N/A）不会被误判。「文字颜色」右侧的 ⓘ 里写了具体阈值。

**指标组间距收紧**

换字体后组与组之间显得松散，这次把组间距与标签间距整体收窄（约 5~7% 的总宽），一行能省出更明显的空间。

**不会再把界面全部藏起来**

浮窗和托盘图标不能同时关闭，至少留一个能点到的入口。真关到最后一个时会自动恢复托盘图标并提示一次。

**细节修正**

- 主题三档按钮在英文界面下不再顶出卡片右边界
- 「文字描边」去掉括号里的说明，正文只留动作名

---

## English

**Row / Column layout**

A new `Row / Col` button next to *Text outline* in the Appearance card flips the overlay between a single line and one metric per line. In column mode the value column lines up regardless of label length — handy for a tall strip along the screen edge.

**Multiple monitors**

Drag the overlay to any display and it remembers which one it was on, restoring there next launch. Unplug that monitor and it falls back to the primary display instead of hiding off-screen. The capture target is unchanged — still the foreground game.

**Turns red past a threshold**

Built-in limits: CPU / GPU temperature ≥ 80°C, VRAM / RAM ≥ 90%. Only that one value turns red, and it returns to its normal colour once back under the limit. Missing readings (N/A) are never flagged. The exact numbers are listed under the ⓘ next to *Text color*.

**Tighter spacing**

Groups sat a little loose after the font change — group and label gaps are now roughly halved, trimming 5–7% off the total width.

**No more hiding every entry point**

The overlay and the tray icon can no longer be switched off at the same time; at least one stays reachable. If you do close the last one, the tray icon comes back with a one-time notice.

**Fixes**

- Theme buttons no longer overflow the card edge in English
- Removed the parenthetical hint from *Text outline*
