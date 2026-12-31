using AzurAssistant.Runtime;

namespace AzurAssistant.Game.Combat;

// 按本场实际发出的换人指令计数。没有稳定号位时不推断失败。
internal sealed class SwitchMonitor
{
    private const int Threshold = 3;
    private readonly int[] failures = new int[4];
    private readonly TimeSpan[] probeAt = new TimeSpan[4];
    private int target, candidate, previousHealth;
    internal int BlockedMask { get; private set; }
    internal bool Blocked(int slot) => (BlockedMask & (1 << slot)) != 0;

    internal bool IsProbe(int slot) => failures[slot] >= Threshold;
    internal void Interrupt() => target = candidate = previousHealth = 0;

    private TimeSpan since, last, deadline;
    internal int UnavailableSlot => Array.FindIndex(failures, n => n >= Threshold);

    internal void Reset()
    {
        Interrupt();
        BlockedMask = 0;
        Array.Clear(probeAt);
        Array.Clear(failures);
    }

    internal void Issued(CombatAction action, TimeSpan now)
    {
        int slot = Destination(action);
        if (slot == 0 || slot == target) return;
        target = slot;
        deadline = now + SlotRotation.SwitchTimeout;
    }

    internal static int Destination(CombatAction action) => action switch
    {
        CombatAction.Slot1 => 1, CombatAction.Slot2 => 2, CombatAction.Slot3 => 3, _ => 0
    };

    // 第三次未确认后仍保留战后恢复标记。仅在两帧有血条时允许一次延后试探。
    internal void Failed(int slot, TimeSpan now, Action<string> log)
    {
        if (++failures[slot] < Threshold) return;
        BlockedMask |= 1 << slot;
        if (failures[slot] == Threshold)
        {
            probeAt[slot] = now + TimeSpan.FromSeconds(30);
            log($"{slot} 号位连续 {Threshold} 次切换未确认，暂停切入，本场结束后安排回血");
        }
        else
            log($"{slot} 号位恢复试探未确认，等待实际出战或战后回血");
    }

    internal void Observe(int slot, TimeSpan now, Action<string> log, int visibleHealth = 0)
    {
        int health = previousHealth & visibleHealth;
        previousHealth = visibleHealth;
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
        BlockedMask &= ~(1 << slot);
        for (int n = 1; n <= 3; n++)
        {
            if (failures[n] != Threshold || now < probeAt[n]) continue;
            if ((health & (1 << n)) != 0)
            {
                if (Blocked(n)) log($"{n} 号位再次可见血条，允许试切一次");
                BlockedMask &= ~(1 << n);
            }
            else BlockedMask |= 1 << n;
        }
        if (target == 0) return;
        if (target != slot)
        {
            if (now < deadline) return;
            Failed(target, now, log);
        }
        target = 0;
    }
}
