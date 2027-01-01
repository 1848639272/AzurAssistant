Build-Release.ps1：在系统临时目录中构建自包含 win-x64 完整程序、EXE 安装包、发布清单与 SHA256，程序说明根据实际配置显示更新仓库。源码中的版本配置不被改写。只向指定空目录输出 program、release 和发布说明；构建缓存可用 -PackageCacheDirectory 指定。

Get-DeltaBases.ps1 从发布记录选择至多七个历史正式版。New-DeltaPackage.ps1 比对旧构建和目标程序，在完整安装包之外生成一份多版本共用的增量包。使用方式见 [安装包构建](../installer/README.md)。
