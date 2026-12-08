# 日常委托列表

- `CommissionOptions.cs` 管理列表项、旧单项设置迁移和各任务组的有效配置。
- `CommissionTask.cs` 使用该项独立的副本、难度、队伍和领取上限，保留已识别目录的收尾回退。
- `UI/MainViewModel.DailyCommissionEntries.cs` 管理列表草稿和顺序。保存后下次一条龙生效。
- 云游戏的进度和确认领取次数按子项记录，重连继续执行剩余子项。
