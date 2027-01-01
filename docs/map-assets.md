# 地图素材来源与本地导入

[APbetterMap 项目说明](https://github.com/KaCarl19/APbetterMap/blob/v1.9.1/README.md#素材来源与免责声明)和[作者发布页](https://github.com/KaCarl19/APbetterMap/releases/tag/v1.9.1)列出了素材来源。新芽山谷和弗利斯城邦底图来自 B 站 Wiki 社区地图，夏露露村底图、点位和点位图标来自星原档案室。APbetterMap 是非官方项目，上游声明未获权利人授权，并注明仅供个人非商业使用、请勿二次分发。这里只引用来源，不附素材。请仅使用你有权使用的本地副本。

准备 Python 3.10+ 和 Pillow 10+。在项目根目录运行下面的命令，将路径换成已解压的 `maps` 目录和应用程序所在目录。第一条只校验，确认目标后再执行第二条。脚本不联网。

```powershell
python scripts/import_map_assets.py --source "./MyCopy/maps" --app "./MyApp"
python scripts/import_map_assets.py --source "./MyCopy/maps" --app "./MyApp" --apply
```

导入目标固定为应用下的 `assets/map`。支持分批导入。`tiles/xysg` 和 `tiles/fls` 中的 256 像素 PNG 保留原路径，每区完整的 32×32 瓦片会生成对应的 `*-overview.jpg`，也可在源目录直接提供同名总览图。缺片且缺总览图时，缩小后可能看不到底图。`native/tex_minimap_200000.webp` 转为 `xll.png`。`poi/tc-<区域编号>.js` 只解析数据，保存为同名 JSON。`poi/icons` 下直属的 PNG 导入 `icons`。也接受已整理的 `xll.png`、点位 JSON 和 `icons`。

默认遇到同名目标会在写入前停止。确认需要替换时，在两条命令中都追加 `--overwrite`。仅替换本次列出的目标，保留其他文件。导入时请保持目录稳定，完成后重启应用。
