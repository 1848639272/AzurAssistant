
## 帧间特征模型实测（2026-12-13，560×520→旋转 10° 对照）

| 模型 | 权重 | 旋转误差 | 匹配数 | 冷/热耗时 |
|---|---|---|---|---|
| ORB | 内置 | 0.07° | 329 | 21 ms / 21 ms |
| AKAZE | 内置 | 0.02° | 103 | 83 ms / 83 ms |
| XFeat（kornia backbone） | 187 KB + 2.6 MB 外部权重 | 0.22° | 210 | 65 ms / 54 ms |
| SuperPoint（AXERA，固定 640×480） | 127 KB + 6.2 MB | 0.02° | 310 | 808 ms / 623 ms |
| LoFTR（SpatialHub eloftr_outdoor_opt） | 122 MB | 0.04° | 1527 | 5.9 s / 2.4 s |

实现要点：
- XFeat：heatmap 是原分辨率（rh×rw），描述子是 rh/8×rw/8 且按 **通道优先**（[1,64,H,W]）排布，必须按 `desc[d*plane+cell]` 取；坐标映射回原图用 `w/heatW`。
- SuperPoint：模型固定 640×480，必须 letterbox（等比+居中+边缘复制），坐标再 `(x-padX)/scale` 反算。
- LoFTR：双目输入 [1,1,480,480]，输出 mkpts0_f/mkpts1_f + mconf，直接给匹配点；太慢（2.4 s），只适合「停下再对」。
