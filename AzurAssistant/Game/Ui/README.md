# 通用游戏画面

- LoadingScreenWait.cs 根据新画面的加载证据控制本地登录和传送等待时限。

- ChallengeSignals.cs 按清单校验并匹配挑战失败标题、复苏按钮和地图操作图标，复用已有信号资源。
- WorldRecoveryTask.cs 负责开工前的战败确认、单次复苏与大世界回读。任务中断后先退出原操作，再复核画面。已有独立战败处理的玩法由自身接管运行中的恢复。
- ExtraRewardTask.cs 负责特殊奖励展示页的返回和新画面确认。
- UiNavigator.cs、MenuRecovery.cs 和 CombatMenuRecovery.cs 负责界面导航、菜单恢复及战斗限制下的恢复。
- CombatRestrictionReader.cs 和 DailyUiRecognizer.cs 识别战斗限制和日常页面。
- RewardLayers.cs、SpecialDungeonNoticeReader.cs 和 WorldHudReader.cs 识别奖励层、特殊副本提示与大世界界面。
