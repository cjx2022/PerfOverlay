# v1.2.6.1

**修复**

- FPS 波动线量程会被单帧异常读数（如启动器瞬时 500+ fps）永久顶高，导致此后 160→30 的落差被压扁：量程不再计入孤立毛刺，旧峰值滚出 5 分钟窗口后回落到对应档位。

## English

**Fixes**

- The FPS sparkline ceiling could be permanently raised by a single outlier reading (for example a launcher briefly reporting 500+ fps), flattening any later 160→30 drop: isolated spikes are now excluded from the scale, and the ceiling drops back to the matching step once the old peak scrolls out of the 5-minute window.

## 产物

`PerfOverlay-1.2.6.1.exe` · 1,612,288 B · sha256 `67647ee0caf87231569ea7acdf5e4421a78a23df411de658b1684e304f545edf`
