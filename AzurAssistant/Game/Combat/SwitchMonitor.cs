using AzurAssistant.Runtime;

namespace AzurAssistant.Game.Combat;

// 按本场实际发出的换人指令计数。没有稳定号位时不推断失败。
internal sealed class SwitchMonitor
{
    private const int Threshold = 3;
    private readonly int[] failures = new int[4];
    private int target, candidate;
    private TimeSpan since, last, deadline;
    internal int UnavailableSlot => Array.FindIndex(failures, n => n >= Threshold);

    internal void Reset()
    {
        target = candidate = 0;
        Array.Clear(failures);
    }

    internal void Issued(CombatAction action, TimeSpan now)
    {
        int slot = action switch
        {
            CombatAction.Slot1 => 1, CombatAction.Slot2 => 2, CombatAction.Slot3 => 3, _ => 0
        };
        if (slot == 0 || slot == target) return;
        target = slot;
        deadline = now + SlotRotation.SwitchTimeout;
    }

    internal void Observe(int slot, TimeSpan now, Action<string> log)
    {
        if (slot is < 1 or > 3 || slot != candidate || now - last > TimeSpan.FromMilliseconds(850))
        {
            candidate = slot;
            since = last = now;
            return;
        }
        last = now;
        if (now - since < TimeSpan.FromMilliseconds(120)) return;
        if (failures[slot] >= Threshold) log($"{slot} 号位已恢复，取消该号位的战后回血");
        failures[slot] = 0;
        if (target == 0) return;
        if (target != slot)
        {
            if (now < deadline) return;
            if (++failures[target] == Threshold)
                log($"{target} 号位连续 {Threshold} 次切换未确认，本场结束后安排回血");
        }
        target = 0;
    }
}
