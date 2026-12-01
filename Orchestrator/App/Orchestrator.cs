using Orchestrator.Config;
using Orchestrator.Core;
using Orchestrator.Enums;
using Orchestrator.Executors;
using Orchestrator.FSModels;
using Orchestrator.Helpers;
using Orchestrator.Models;
using Orchestrator.Models.NetWorkModels;

namespace Orchestrator.App;

internal sealed class Orchestrator
{
    private const int CheckRunMain = 0;
    private const int CheckAlreadyDone = 2;
    private const string VmNamePattern = @"^(?!-)(?![0-9]+$)[A-Za-z0-9-]{1,15}(?<!-)$";

    private readonly AppConfig _config;
    private readonly RunScriptManager _runManager;
    private readonly ScriptModel _setupVmModel;
    private readonly ScriptModel _installSoftModel;
    private readonly ConsoleModelViewer _viewer;
    private readonly Logger _logger;
    private readonly Step? _firstStep;
    private readonly AzureExecutor _azureExecutor;
    private ScriptModel _activeModel;

    private Host _host => _runManager.StateKeeper.CurrentHost!;

    public Orchestrator(AppConfig config, string scriptsRoot)
    {
        _config = config;
        _runManager = new RunScriptManager(config, scriptsRoot);
        var factory = new ScriptModelFactory();
        _setupVmModel = factory.Create(Path.Combine(scriptsRoot, "SetupVM"));
        _installSoftModel = factory.Create(Path.Combine(scriptsRoot, "InstallSoft"));
        _firstStep = FindFirstStep(_setupVmModel.Root);
        _activeModel = _setupVmModel;
        _viewer = new ConsoleModelViewer(this);
        _viewer.FixWindowSize(CountNodes(_setupVmModel.Root));
        _logger = new Logger();
        _azureExecutor = new AzureExecutor { RunManager = _runManager };
    }

    private static int CountNodes(Suite suite)
    {
        var count = 1 + suite.Steps.Count;
        foreach (var child in suite.ChildSuites)
            count += CountNodes(child);
        return count;
    }

    public void Start()
    {
        while (true)
        {
            if (!SelectHost())
                return;
            VmLoop();
        }
    }

    private bool SelectHost()
    {
        while (true)
        {
            _viewer.SetHeader(new[] { "Select host" });
            var items = new List<string>
            {
                $"1. {_config.Vm.Host}",
                "2. Add Host",
                "3. Azure Management",
                "0. Exit",
            };
            var choice = _viewer.ShowMenu(items);

            if (choice == items.Count - 1)
            {
                Console.CursorVisible = true;
                Environment.Exit(0);
            }

            if (choice == 1)
            {
                AddHostLoop();
                continue;
            }

            if (choice == 2)
            {
                AzureManagementLoop();
                continue;
            }

            var initializer = new Initializer(_runManager);
            initializer.LoadHost();
            RefreshHeader();
            return true;
        }
    }

    private void AddHostLoop()
    {
        _viewer.SetHeader(new[] { "Add Host" });
        var items = new List<string> { "0. Back" };
        while (true)
        {
            var choice = _viewer.ShowMenu(items);
            if (choice == items.Count - 1)
                return;
        }
    }

    private void AzureManagementLoop()
    {
        var initializer = new Initializer(_runManager);
        initializer.LoadAgentPool();
        var pool = _runManager.StateKeeper.AgentPool!;

        while (true)
        {
            var agents = _azureExecutor.GetPoolAgents(pool.Name);
            _viewer.SetHeader(new[] { $"Pool: {pool.Name}" });

            var items = new List<string>();
            for (var i = 0; i < agents.Count; i++)
                items.Add($"{i + 1}. {agents[i].Name}  ({(agents[i].Running ? "On" : "Off")}, {(agents[i].Online ? "Online" : "Offline")})");
            items.Add("0. Back");

            var choice = _viewer.ShowMenu(items);
            if (choice == items.Count - 1)
                return;

            AgentActionsLoop(pool.Name, agents[choice]);
        }
    }

    private void AgentActionsLoop(string poolName, AgentFSModel agent)
    {
        while (true)
        {
            _viewer.SetHeader(new[]
            {
                $"Pool: {poolName}",
                $"Agent: {agent.Name}  status: {(agent.Running ? "On" : "Off")}  connection: {(agent.Online ? "Online" : "Offline")}",
            });
            var items = new List<string>
            {
                "1. Turn On / Off",
                "2. Remove agent",
                "3. Set vstest capability",
                "0. Back",
            };
            var choice = _viewer.ShowMenu(items);
            if (choice == items.Count - 1)
                return;

            if (choice == 0)
            {
                if (!TurnOnOffAgentLoop(agent))
                    return;
            }
            else if (choice == 1)
            {
                if (RemoveAgent(agent))
                    return;
            }
            else if (choice == 2)
            {
                SetVsTestCapability(agent);
            }
        }
    }

    private bool TurnOnOffAgentLoop(AgentFSModel agent)
    {
        var items = new List<string> { "1. On", "2. Off", "0. Back" };
        var choice = _viewer.ShowMenu(items);
        if (choice == items.Count - 1)
            return true;

        var turnOff = choice == 1;
        _viewer.BeginRun();
        WriteLine($"[AGENT {agent.Name}: turning {(turnOff ? "off" : "on")}]");
        try
        {
            _azureExecutor.TurnOnOffAgent(agent.Name, turnOff);
            agent.Running = !turnOff;
            WriteLine($"[AGENT {agent.Name}: done]");
        }
        catch (Exception exception)
        {
            WriteLine($"[AGENT {agent.Name}: failed — {exception.Message}]");
        }
        _viewer.ResumeAfterRun();
        return true;
    }

    private void SetVsTestCapability(AgentFSModel agent)
    {
        _viewer.BeginRun();
        WriteLine($"[AGENT {agent.Name}: setting capability vstest=1]");
        try
        {
            _azureExecutor.SetAgentCapability(agent.Name, "vstest", "1");
            WriteLine($"[AGENT {agent.Name}: done]");
        }
        catch (Exception exception)
        {
            WriteLine($"[AGENT {agent.Name}: failed — {exception.Message}]");
        }
        _viewer.ResumeAfterRun();
    }

    private bool RemoveAgent(AgentFSModel agent)
    {
        var confirmed = _viewer.ConfirmInHeader($"Remove agent {agent.Name}?  (y = confirm, any other = cancel)");
        if (!confirmed)
            return false;

        _viewer.BeginRun();
        WriteLine($"[AGENT {agent.Name}: removing]");
        try
        {
            _azureExecutor.RemoveAgent(agent.Name);
            WriteLine($"[AGENT {agent.Name}: removed]");
            _viewer.ResumeAfterRun();
            return true;
        }
        catch (Exception exception)
        {
            WriteLine($"[AGENT {agent.Name}: failed — {exception.Message}]");
            _viewer.ResumeAfterRun();
            return false;
        }
    }

    private void VmLoop()
    {
        while (true)
        {
            _viewer.SetHeader(new[] { "Select VM" });
            var items = new List<string>();
            for (var i = 0; i < _host.VMs.Count; i++)
                items.Add($"{i + 1}. {_host.VMs[i].Name}");
            items.Add($"{_host.VMs.Count + 1}. Create new VM");
            items.Add("0. Back");

            var choice = _viewer.ShowMenu(items);
            if (choice == items.Count - 1)
                return;

            VM vm;
            if (choice == items.Count - 2)
            {
                var app = ReadOfficeApp();
                if (app is null)
                    continue;
                var isWeb = ReadIsWeb();
                if (isWeb is null)
                    continue;
                var name = ReadVmName();
                if (name is null)
                    continue;
                vm = new VM { Name = name, OfficeApp = app.Value, IsWeb = isWeb.Value };
                vm.NetExecutor = new NetExecutor(ExecutorTarget.VM) { RunManager = _runManager };
                vm.SingBoxExecutor = new SingBoxExecutor { RunManager = _runManager };
            }
            else
            {
                vm = _host.VMs[choice];
            }

            var initializer = new Initializer(_runManager);
            initializer.LoadVmInfo(vm);
            RefreshHeader();
            VmActionsLoop(vm);
        }
    }

    private OfficeApp? ReadOfficeApp()
    {
        _viewer.SetHeader(new[] { "Create new VM" });
        var apps = Enum.GetValues<OfficeApp>();
        var items = new List<string>();
        for (var i = 0; i < apps.Length; i++)
            items.Add($"{i + 1}. {apps[i]}");
        items.Add("0. Back");

        var choice = _viewer.ShowMenu(items);
        if (choice == items.Count - 1)
            return null;
        return apps[choice];
    }

    private bool? ReadIsWeb()
    {
        _viewer.SetHeader(new[] { "Create new VM" });
        var items = new List<string> { "1. Desktop", "2. Web", "0. Back" };

        var choice = _viewer.ShowMenu(items);
        if (choice == items.Count - 1)
            return null;
        return choice == 1;
    }

    private string? ReadVmName()
    {
        _viewer.SetHeader(new[] { "Create new VM" });
        while (true)
        {
            var name = _viewer.ReadLine("VM name (empty = back): ");
            if (name.Length == 0)
                return null;

            if (!RegexHelper.Matches(VmNamePattern, name))
            {
                _viewer.SetHeader(new[] { "Create new VM", $"Invalid name '{name}': latin letters, digits and '-', up to 15 chars, not only digits, no '-' at the edges" });
                continue;
            }

            var existingNames = _host.HyperVExecutor.GetVMNames();
            if (existingNames.Any(existing => existing.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                _viewer.SetHeader(new[] { "Create new VM", $"VM '{name}' already exists on this host" });
                continue;
            }

            return name;
        }
    }

    private void VmActionsLoop(VM vm)
    {
        var items = new List<string>
        {
            "1. Setup VM",
            "2. Setup Network",
            "3. Install Soft",
            "4. Full Setup",
            "5. Remove Machine",
            "6. Restart Machine",
            "0. Back",
        };
        while (true)
        {
            var choice = _viewer.ShowMenu(items);
            if (choice == 0)
                RunModel(_setupVmModel);
            else if (choice == 1)
                NetworkStepsLoop(vm);
            else if (choice == 2)
                RunModel(_installSoftModel);
            else if (choice == 3)
                FullSetup(vm);
            else if (choice == 4)
                RemoveMachine(vm);
            else if (choice == 5)
                RestartMachine(vm);
            else
                return;
        }
    }

    private void RunModel(ScriptModel model)
    {
        _activeModel = model;
        _viewer.ShowTree(model);
    }

    private void NetworkStepsLoop(VM vm)
    {
        var networkSetup = new NetworkSetup(_runManager.StateKeeper);
        var steps = networkSetup.GetSteps();
        var items = new List<string>();
        for (var i = 0; i < steps.Count; i++)
            items.Add($"{i + 1}. {steps[i].Name}");
        items.Add("-1.Configure all");   
        items.Add("0. Back");

        while (true)
        {
            var choice = _viewer.ShowMenu(items);
            if (choice == items.Count - 2)
            {
                for(int i = 0; i < items.Count - 2; i++)
                {
                    var result = RunNetworkStep(steps[i].Name, steps[i].Run);
                    if(!result)
                    {
                        WriteLine($"NETWORK Full Setup failed on step '{steps[i].Name}'");
                        break;
                    }
                }

                WriteLine($"NETWORK Full Setup completed successfully!");
                continue;
            }
                
            if (choice == items.Count - 1)
                return;

            RunNetworkStep(steps[choice].Name, steps[choice].Run);
        }
    }

    private bool RunNetworkStep(string name, Action action)
    {
        _viewer.BeginRun();
        _logger.SetContext("network/" + name);
        WriteLine($"[NETWORK {name}]");
        try
        {
            action();
            WriteLine($"[NETWORK {name}: done]");
            RefreshHeader();
            _viewer.ResumeAfterRun();
            return true;
        }
        catch (Exception exception)
        {
            WriteLine($"[NETWORK {name}: failed — {exception.Message}]");
            RefreshHeader();
            _viewer.ResumeAfterRun();
            return false;
        }
    }

    private void FullSetup(VM vm)
    {
        _viewer.BeginRun();
        _activeModel = _setupVmModel;
        if (!RunSuite(_setupVmModel.Root))
        {
            FinishFullSetup("Setup VM failed");
            return;
        }
        _setupVmModel.Root.Recalculate();

        var networkSetup = new NetworkSetup(_runManager.StateKeeper);
        try
        {
            networkSetup.Configure();
        }
        catch (Exception exception)
        {
            FinishFullSetup($"Setup Network failed — {exception.Message}");
            return;
        }
        RefreshHeader();

        _activeModel = _installSoftModel;
        if (!RunSuite(_installSoftModel.Root))
        {
            FinishFullSetup("Install Soft failed");
            return;
        }
        _installSoftModel.Root.Recalculate();

        FinishFullSetup("Full setup done");
    }

    private void FinishFullSetup(string message)
    {
        WriteLine($"[FULL SETUP: {message}]");
        _viewer.ResumeAfterRun();
    }

    private void RemoveMachine(VM vm)
    {
        var confirmed = _viewer.ConfirmInHeader($"Remove VM {vm.Name}?  This deletes the VM and its VHDX.  (y = confirm, any other = cancel)");
        if (!confirmed)
            return;

        _viewer.BeginRun();
        WriteLine($"[REMOVE MACHINE {vm.Name}]");
        try
        {
            _host.HyperVExecutor.RemoveMachine(vm.Name, _config.Paths.VmDir);
            WriteLine($"[REMOVE MACHINE {vm.Name}: done]");
        }
        catch (Exception exception)
        {
            WriteLine($"[REMOVE MACHINE {vm.Name}: failed — {exception.Message}]");
        }
        RefreshHeader();
        _viewer.ResumeAfterRun();
    }

    private void RestartMachine(VM vm)
    {
        var confirmed = _viewer.ConfirmInHeader($"Restart VM {vm.Name}?  Machine may run and unsaved data could be lost.  (y = confirm, any other = cancel)");
        if (!confirmed)
            return;

        _viewer.BeginRun();
        WriteLine($"[RESTART MACHINE {vm.Name}]");
        try
        {
            _host.HyperVExecutor.RestartMachine(vm.Name);
            WriteLine($"[RESTART MACHINE {vm.Name}: done]");
        }
        catch (Exception exception)
        {
            WriteLine($"[RESTART MACHINE {vm.Name}: failed — {exception.Message}]");
        }
        RefreshHeader();
        _viewer.ResumeAfterRun();
    }

    private void RefreshHeader()
    {
        var state = _runManager.StateKeeper;
        var host = state.CurrentHost;
        var server = host?.PythonServer;
        var vm = state.CurrentVm;
        _viewer.SetHeader(new[]
        {
            host is null ? "Host:" : $"Host:  switch={host.SwitchName}  nat={host.NatNet?.Alias}  ip={host.NatNetInterface?.IP}",
            server is null ? "Python server:" : $"Python server:  {(server.Alive ? "up" : "down")}  socks={server.ProxyConnections.FirstOrDefault()}  dns={server.DnsConnections.Keys.FirstOrDefault()}",
            vm is null ? "VM:" : $"VM:'{vm.Name}' app={vm.OfficeApp}  running={vm.Running}  ip={vm.NatNetInterface?.IP} sing-box={vm.SingBoxRunning} proxy={vm.ProxyAddress} dns={vm.DnsAddress?.Port}",
        });
    }

    private bool ConfirmFirstStep(Step step)
    {
        var confirmed = _viewer.ConfirmInHeader($"Run {step}?  This wipes the VM.  (y = confirm, any other = cancel)");
        if (!confirmed)
            WriteLine($"[{step}] cancelled");
        return confirmed;
    }

    private static Step? FindFirstStep(Suite suite)
    {
        if (suite.Steps.Count > 0)
            return suite.Steps[0];
        foreach (var childSuite in suite.ChildSuites)
        {
            var found = FindFirstStep(childSuite);
            if (found is not null)
                return found;
        }
        return null;
    }

    public void Run(IScriptNode node)
    {
        if (node is Step step)
            RunStep(step);
        else if (node is Suite suite)
            RunSuite(suite);

        _activeModel.Root.Recalculate();
        _viewer.ResumeAfterRun();
    }

    private bool RunSuite(Suite suite)
    {
        foreach (var step in suite.Steps)
        {
            if (!RunStep(step))
                return false;
        }
        foreach (var childSuite in suite.ChildSuites)
        {
            if (!RunSuite(childSuite))
                return false;
        }
        return true;
    }

    private bool RunStep(Step step)
    {
        if (ReferenceEquals(step, _firstStep) && !ConfirmFirstStep(step))
            return false;

        if (!step.HasCheck)
        {
            var okNoCheck = RunMain(step);
            if (okNoCheck) step.State = StepState.NoCheck;
            return okNoCheck;
        }

        _logger.SetContext(step + "/check");
        WriteLine($"[CHECK {step}]");
        var checkResult = _runManager.ExecuteFileScript(step.CheckPath, WriteLine);
        RefreshHeader();
        if (checkResult.ExitCode == CheckAlreadyDone)
        {
            WriteLine($"[CHECK RESULT: already done — skipping main]");
            step.State = StepState.AlreadyDone;
            return true;
        }
        if (checkResult.ExitCode != CheckRunMain)
        {
            WriteLine($"[CHECK RESULT: failed (exit {checkResult.ExitCode}) — main not run]");
            step.State = StepState.Failed;
            return false;
        }

        WriteLine($"[CHECK RESULT: needs work — running main]");
        var ok = RunMain(step);
        return ok;
    }

    private bool RunMain(Step step)
    {
        _logger.SetContext(step + "/main");
        WriteLine($"[STEP {step}]");
        var result = _runManager.ExecuteFileScript(step.ScriptPath, WriteLine);
        RefreshHeader();
        if (result.ExitCode == 0)
        {
            step.State = StepState.Passed;
            return true;
        }
        step.State = StepState.Failed;
        return false;
    }

    private void WriteLine(string line)
    {
        _logger.Write(line);
        _viewer.WriteOutput(line);
    }
}
