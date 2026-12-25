using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>M6.2: remote SSH device registry + cross-platform path edges.</summary>
public sealed class M62RemoteDevicesTests
{
    private sealed class FakeRemoteService : IRemoteService
    {
        public event Action<RemoteStatusEvent>? StatusChanged;
        public event Action<RemoteClosedEvent>? Closed;
        public List<RemoteHostDto> Hosts { get; } = [];
        public List<RemoteProjectEntryDto> Entries { get; } = [];
        public bool AutoReconnect { get; set; } = true;
        public string? LastMethod { get; private set; }

        public Task<RemoteListHostsResult> ListHostsAsync(CancellationToken ct = default) =>
            Task.FromResult(Snapshot());

        public Task<RemoteHostDto> SaveHostAsync(RemoteSaveHostParams request, CancellationToken ct = default)
        {
            LastMethod = "saveHost";
            var host = new RemoteHostDto
            {
                Id = request.Id,
                DisplayName = request.DisplayName,
                Target = request.Target,
                ConnectionStatus = "offline",
            };
            Hosts.RemoveAll(item => item.Id == request.Id);
            Hosts.Add(host);
            return Task.FromResult(host);
        }

        public Task<RemoteRemoveHostResult> RemoveHostAsync(string hostId, CancellationToken ct = default)
        {
            LastMethod = "removeHost";
            Hosts.RemoveAll(item => item.Id == hostId);
            Entries.RemoveAll(item => item.HostId == hostId);
            return Task.FromResult(new RemoteRemoveHostResult { Removed = hostId, Hosts = Hosts.ToArray() });
        }

        public Task<RemoteHostDto> ConnectAsync(string hostId, CancellationToken ct = default)
        {
            LastMethod = "connect";
            var index = Hosts.FindIndex(item => item.Id == hostId);
            Hosts[index] = Hosts[index] with { ConnectionStatus = "online" };
            return Task.FromResult(Hosts[index]);
        }

        public Task<RemoteDisconnectResult> DisconnectAsync(string hostId, CancellationToken ct = default)
        {
            LastMethod = "disconnect";
            var index = Hosts.FindIndex(item => item.Id == hostId);
            var already = index < 0 || !Hosts[index].Online;
            if (index >= 0) Hosts[index] = Hosts[index] with { ConnectionStatus = "offline" };
            return Task.FromResult(new RemoteDisconnectResult
            {
                HostId = hostId,
                ConnectionStatus = "offline",
                AlreadyDisconnected = already,
            });
        }

        public Task<RemoteListHostsResult> StatusAsync(CancellationToken ct = default) =>
            Task.FromResult(Snapshot());

        public Task<RemoteListHostsResult> ReadDirectoryAsync(CancellationToken ct = default) =>
            Task.FromResult(Snapshot());

        public Task<RemoteProjectEntryDto> AddProjectAsync(RemoteAddProjectParams request,
            CancellationToken ct = default)
        {
            LastMethod = "addProject";
            var entry = new RemoteProjectEntryDto
            {
                Id = $"{request.HostId}:{request.Project.ProjectId}",
                HostId = request.HostId,
                ProjectId = request.Project.ProjectId,
                Name = request.Project.Name,
                Roots = request.Project.Roots,
            };
            Entries.Add(entry);
            return Task.FromResult(entry);
        }

        public Task<RemoteRemoveProjectResult> RemoveProjectAsync(string entryId,
            CancellationToken ct = default)
        {
            LastMethod = "removeProject";
            Entries.RemoveAll(item => item.Id == entryId);
            return Task.FromResult(new RemoteRemoveProjectResult { Removed = entryId });
        }

        public Task<RemoteAutoReconnectResult> SetAutoReconnectAsync(bool enabled,
            CancellationToken ct = default)
        {
            LastMethod = "setAutoReconnect";
            AutoReconnect = enabled;
            return Task.FromResult(new RemoteAutoReconnectResult { AutoReconnect = enabled });
        }

        public void RaiseStatus(RemoteStatusEvent status) => StatusChanged?.Invoke(status);
        public void RaiseClosed(RemoteClosedEvent closed) => Closed?.Invoke(closed);
        public void Dispose() { }

        private RemoteListHostsResult Snapshot() => new()
        {
            Hosts = Hosts.ToArray(),
            Entries = Entries.ToArray(),
            AutoReconnect = AutoReconnect,
        };
    }

    [Fact]
    public void Command_line_splitter_keeps_quoted_windows_paths_together()
    {
        var args = CommandLineSplitter.Split(
            "--home=\"C:\\Users\\Some User\\set\" --workspace=C:\\ws --idle-ttl=5");
        Assert.Equal(new[]
        {
            "--home=C:\\Users\\Some User\\set",
            "--workspace=C:\\ws",
            "--idle-ttl=5",
        }, args);
    }

    [Fact]
    public void Normalize_relative_handles_root_and_backslashes()
    {
        Assert.Equal(string.Empty, FileTreeViewModel.NormalizeRelative(null));
        Assert.Equal(string.Empty, FileTreeViewModel.NormalizeRelative("/"));
        Assert.Equal(string.Empty, FileTreeViewModel.NormalizeRelative("\\"));
        Assert.Equal("README.md", FileTreeViewModel.NormalizeRelative("/README.md"));
        Assert.Equal("docs/a.txt", FileTreeViewModel.NormalizeRelative(@"\docs\a.txt"));
        Assert.Equal("docs/a.txt", FileTreeViewModel.NormalizeRelative("docs\\a.txt"));
    }

    [Fact]
    public async Task Save_connect_disconnect_and_remove_host_round_trip()
    {
        var fake = new FakeRemoteService();
        using var vm = new RemoteDevicesViewModel(fake);

        await vm.LoadAsync();
        Assert.Empty(vm.Hosts);
        Assert.True(vm.AutoReconnect);

        vm.Host = "dev.example.com";
        vm.Username = "deploy";
        vm.PortText = "2222";
        vm.DisplayName = "Dev box";
        await vm.SaveHostAsync();

        var row = Assert.Single(vm.Hosts);
        Assert.Equal("Dev box", row.Label);
        Assert.Equal("deploy@dev.example.com:2222", row.TargetText);
        Assert.Equal("离线", row.StatusText);

        await vm.ConnectAsync(row);
        Assert.Equal("在线", Assert.Single(vm.Hosts).StatusText);

        await vm.DisconnectAsync(row);
        Assert.Equal("离线", Assert.Single(vm.Hosts).StatusText);

        await vm.RemoveHostAsync(row);
        Assert.Empty(vm.Hosts);
        Assert.Equal("removeHost", fake.LastMethod);
    }

    [Fact]
    public async Task Add_project_requires_a_selected_host_and_remove_selected_works()
    {
        var fake = new FakeRemoteService();
        await fake.SaveHostAsync(new RemoteSaveHostParams
        {
            Id = "host-1",
            Target = new RemoteHostTargetDto { Host = "dev.example.com", Username = "deploy" },
        });
        using var vm = new RemoteDevicesViewModel(fake);
        await vm.LoadAsync();

        vm.ProjectId = "proj-1";
        vm.ProjectName = "API";
        vm.ProjectRoot = "/srv/api";
        await vm.AddProjectAsync();
        var project = Assert.Single(vm.Projects);
        Assert.Equal("API", project.Label);
        Assert.Equal("/srv/api", project.RootText);

        vm.SelectedProject = project;
        await vm.RemoveSelectedProjectAsync();
        Assert.Empty(vm.Projects);
    }

    [Fact]
    public async Task Status_event_refreshes_the_registry()
    {
        var fake = new FakeRemoteService();
        using var vm = new RemoteDevicesViewModel(fake);
        await vm.LoadAsync();
        fake.RaiseStatus(new RemoteStatusEvent { SourceServerId = "srv-1", State = "online" });
        // Inline dispatcher: the handler runs synchronously and kicks a background reload.
        Assert.Contains("online", vm.StatusText);
    }

    [Fact]
    public async Task Rpc_remote_service_uses_the_contract_methods()
    {
        var transport = new TestTransport();
        var methods = new List<string>();
        transport.Responder = frame =>
        {
            var request = JsonSerializer.Deserialize(frame, ZCodeJson.Info<RpcRequestEnvelope>())!;
            methods.Add(request.Method);
            return request.Method switch
            {
                DomainProtocol.Methods.RemoteListHosts => TestTransport.Respond(frame,
                    """{"hosts":[],"entries":[],"autoReconnect":true}"""),
                DomainProtocol.Methods.RemoteStatus => TestTransport.Respond(frame,
                    """{"hosts":[],"entries":[],"autoReconnect":true}"""),
                DomainProtocol.Methods.RemoteSaveHost => TestTransport.Respond(frame,
                    """{"id":"h1","kind":"ssh","target":{"host":"h"},"connectionStatus":"offline"}"""),
                DomainProtocol.Methods.RemoteRemoveHost => TestTransport.Respond(frame,
                    """{"removed":"h1","hosts":[]}"""),
                DomainProtocol.Methods.RemoteDisconnect => TestTransport.Respond(frame,
                    """{"hostId":"h1","connectionStatus":"offline","alreadyDisconnected":false}"""),
                DomainProtocol.Methods.RemoteSetAutoReconnect => TestTransport.Respond(frame,
                    """{"autoReconnect":false}"""),
                _ => null,
            };
        };
        var rpc = new RpcClient(transport);
        await rpc.StartAsync();
        using var service = new RpcRemoteService(rpc);

        Assert.True((await service.ListHostsAsync()).AutoReconnect);
        await service.SaveHostAsync(new RemoteSaveHostParams
        {
            Id = "h1",
            Target = new RemoteHostTargetDto { Host = "h" },
        });
        await service.RemoveHostAsync("h1");
        await service.DisconnectAsync("h1");
        Assert.False((await service.SetAutoReconnectAsync(false)).AutoReconnect);
        await service.StatusAsync();

        Assert.Equal(new[]
        {
            DomainProtocol.Methods.RemoteListHosts,
            DomainProtocol.Methods.RemoteSaveHost,
            DomainProtocol.Methods.RemoteRemoveHost,
            DomainProtocol.Methods.RemoteDisconnect,
            DomainProtocol.Methods.RemoteSetAutoReconnect,
            DomainProtocol.Methods.RemoteStatus,
        }, methods);
        await rpc.DisposeAsync();
    }
}
