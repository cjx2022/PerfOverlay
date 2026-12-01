## v1.1.0

### 新增

- **横排 / 竖排布局**：外观卡片「文字描边」右侧新增双段按钮，一键切换；竖排下每个指标单占一行，数值成列对齐。
- **显示器切换**：浮窗位置行新增 `1|2` 分段按钮，点击直接切到目标显示器；单屏时自动隐藏。
- **多显示器**：浮窗可拖至任意显示器并记住位置，重启后回到该屏；目标显示器不存在时回落主屏。
- **阈值变色**：CPU / GPU 温度 ≥ 80 °C、显存 / 内存占用 ≥ 90 % 时对应数值转红，回落自动恢复；无有效读数不参与判定。
- **阈值说明**：「文字颜色」右侧 ⓘ 内置阈值列表。

### 优化

- 指标组间距与标签间距收紧，三档字号下总宽减少约 6 %，组间不再留大片空白。
- 采集初始化移至后台线程，浮窗出现后立即可操作。
- 竖排布局的标签列与数值列统一到最宽项，读数稳定成列。

### 修复

- 浮窗与托盘图标互斥：浮窗隐藏时托盘开关禁用并说明原因；两者同时关闭时自动恢复托盘图标。
- 切换显示器后按目标屏重新计算尺寸与位置，不再出现缩放不一致或落位偏移。
- 位置偏移换算重复扣减边距，导致拖动或切屏后位置漂移。
- 切换横排 / 竖排时保留自定义位置，不再弹回右上角。
- 英文界面「主题」三档按钮超出卡片右边界。
- 上次退出时浮窗为隐藏状态，手动启动后浮窗不显示。

---

## English

### Added

- **Row / column layout**: a `Row / Col` segment next to *Text outline* switches between a single line and one metric per line; values align in a column.
- **Display switch**: a `1|2` segment in the Position row moves the overlay to the target display; hidden on single-display systems.
- **Multi-monitor**: the overlay can be dragged to any display and reopens there; falls back to the primary display when that monitor is unavailable.
- **Threshold highlighting**: CPU / GPU ≥ 80 °C or VRAM / RAM usage ≥ 90 % turns the value red and restores automatically; invalid readings are never flagged.
- **Threshold reference**: the ⓘ next to *Text color* lists the built-in limits.

### Improved

- Tighter gaps between metric groups and labels: about 6 % narrower overall at all three font sizes.
- Capture initialisation moved off the UI thread; the overlay is interactive as soon as it appears.
- Column layout aligns label and value columns to the widest item.

### Fixed

- Overlay and tray icon are mutually exclusive: the tray switch is disabled while the overlay is hidden, and the tray icon is restored if both would be off.
- Size and position are recomputed for the target display after a monitor switch — no scaling mismatch or offset drift.
- Position offset subtracted the edge margin twice, causing drift after dragging or switching displays.
- Switching between row and column layout keeps a custom position instead of returning to the top-right corner.
- Theme segments overflowed the card's right edge in the English UI.
- The overlay stayed hidden on manual launch when it was hidden at last exit.
