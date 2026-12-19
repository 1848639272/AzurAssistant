using System.IO;
using System.Security.Principal;
using System.Xml.Linq;

namespace AzurAssistant.Platform;

internal sealed record LoginTask(string Executable, bool Enabled = true);

// Task Scheduler 2.0, current interactive account only. Never register a password or a service identity.
internal sealed class WindowsLoginTasks(SecurityIdentifier user)
{
    internal const string Source = "AzurAssistant.41485CB6-B2A3-4A39-A2EB-D3B8A15C70B4.Login";
    internal string Name => "AzurAssistant-Login-" + user.Value;
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const int InteractiveToken = 3, Create = 2, Update = 4, NoPrincipalAce = 16;
    private const string Security = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";

    private static dynamic Root()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        return service.GetFolder(@"\");
    }

    internal LoginTask? Read()
    {
        dynamic folder = Root();
        string xml;
        try { xml = (string)folder.GetTask(Name).Xml; }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { return null; }
        return Parse(xml);
    }

    internal void Write(LoginTask? task, bool update)
    {
        dynamic folder = Root();
        if (task is null) folder.DeleteTask(Name, 0);
        else folder.RegisterTask(Name, Xml(task), (update ? Update : Create) | NoPrincipalAce,
            user.Value, null, InteractiveToken, Security);
    }

    internal string Xml(LoginTask task)
    {
        var xml = XElement.Parse("""
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Source />
                <Description>蔚蓝助手 · 当前用户登录 Windows 时启动，可在助手设置中关闭。</Description>
              </RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId /></LogonTrigger></Triggers>
              <Principals><Principal id="User">
                <UserId /><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel>
              </Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowStartOnDemand>false</AllowStartOnDemand>
                <Enabled>true</Enabled><ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
              </Settings>
              <Actions Context="User"><Exec><Command /><WorkingDirectory /></Exec></Actions>
            </Task>
            """);
        xml.Descendants(Ns + "Source").Single().Value = Source;
        foreach (var id in xml.Descendants(Ns + "UserId")) id.Value = user.Value;
        xml.Descendants(Ns + "Command").Single().Value = task.Executable;
        xml.Descendants(Ns + "WorkingDirectory").Single().Value = Path.GetDirectoryName(task.Executable)!;
        xml.Element(Ns + "Settings")!.SetElementValue(Ns + "Enabled", task.Enabled);
        return xml.ToString(SaveOptions.DisableFormatting);
    }

    internal LoginTask Parse(string description)
    {
        var xml = XElement.Parse(description);
        var principal = Only(xml, "Principals", "Principal");
        var trigger = Only(xml, "Triggers", "LogonTrigger");
        var exec = Only(xml, "Actions", "Exec");
        var command = (string?)exec?.Element(Ns + "Command");
        if ((string?)xml.Element(Ns + "RegistrationInfo")?.Element(Ns + "Source") != Source ||
            principal is null || trigger is null || exec is null ||
            !MatchesAccount(principal) || !MatchesAccount(trigger) ||
            (string?)principal.Element(Ns + "LogonType") != "InteractiveToken" ||
            (string?)principal.Element(Ns + "RunLevel") != "HighestAvailable" ||
            !string.IsNullOrEmpty((string?)exec.Element(Ns + "Arguments")) ||
            string.IsNullOrWhiteSpace(command) || !Path.IsPathFullyQualified(command) ||
            !LoginStartup.IsAssistant(command) ||
            !string.Equals(Path.GetDirectoryName(command), (string?)exec.Element(Ns + "WorkingDirectory"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("同名计划任务与助手的登录配置不符，已保留原任务。请检查 Windows 任务计划程序。");
        return new(command, (bool?)xml.Element(Ns + "Settings")?.Element(Ns + "Enabled") != false &&
            (bool?)trigger.Element(Ns + "Enabled") != false);
    }

    private static XElement? Only(XElement xml, string parent, string child) =>
        xml.Element(Ns + parent)?.Elements().ToArray() is [var one] && one.Name == Ns + child ? one : null;

    private bool MatchesAccount(XElement node)
    {
        var name = (string?)node.Element(Ns + "UserId");
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.StartsWith("S-", StringComparison.OrdinalIgnoreCase)) return name == user.Value;
        using var current = WindowsIdentity.GetCurrent();
        if (user == current.User) return name.Equals(current.Name, StringComparison.OrdinalIgnoreCase);
        // Task Scheduler may return a qualified logon name instead of a SID for another session.
        return new NTAccount(name).Translate(typeof(SecurityIdentifier)).Equals(user);
    }
}
