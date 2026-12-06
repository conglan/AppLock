using AppLock.Service;
using Microsoft.Extensions.Hosting.WindowsServices;

var builder = Host.CreateApplicationBuilder(args);

// 支持以 Windows 服务方式运行，也支持控制台调试
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "AppLock";
});

builder.Services.AddHostedService<LockerWorker>();

var host = builder.Build();
host.Run();
