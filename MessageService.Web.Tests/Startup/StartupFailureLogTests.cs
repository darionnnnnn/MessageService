using MessageService.Web.Startup;
using Microsoft.Extensions.Hosting;
using NLog;
using NLog.Config;
using NLog.Targets;

namespace MessageService.Web.Tests.Startup;

public class StartupFailureLogTests
{
    private static (LogFactory Factory, MemoryTarget Target) CreateLogFactory()
    {
        var factory = new LogFactory();
        var target = new MemoryTarget("memory") { Layout = "${level}|${message}" };
        var configuration = new LoggingConfiguration(factory);
        configuration.AddRuleForAllLevels(target);
        factory.Configuration = configuration;
        return (factory, target);
    }

    [Fact]
    public void Write_HostAbortedException_LogsNothing()
    {
        var (factory, target) = CreateLogFactory();
        using var _ = factory;

        StartupFailureLog.Write(new HostAbortedException(), factory);

        Assert.Empty(target.Logs);
    }

    [Fact]
    public void Write_OtherException_LogsReason()
    {
        var (factory, target) = CreateLogFactory();
        using var _ = factory;

        StartupFailureLog.Write(new InvalidOperationException("缺少設定"), factory);

        var line = Assert.Single(target.Logs);
        Assert.Contains("啟動失敗", line);
        Assert.Contains("缺少設定", line);
    }
}
