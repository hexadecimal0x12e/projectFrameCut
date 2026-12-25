using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;

namespace projectFrameCut.Frontend.Tests;

[TestClass]
[DoNotParallelize]
public sealed class MessagingServicesTests
{
    [TestInitialize]
    public void Init() => SettingsManagerAndSchedulingTests.EnsureSettingsInitialized();

    [TestMethod]
    public void InitIsIdempotentAndGetSettingCallbackReturnsSettingValue()
    {
        MessagingServices.Init();
        var service = MessagingServices.MessagingService;
        MessagingServices.Init();
        Assert.AreSame(service, MessagingServices.MessagingService);

        var key = "msg_test_" + Guid.NewGuid().ToString("N");
        try
        {
            SettingsManager.WriteSetting(key, "hello-world");
            var value = service.Call(MessagingServices.ProgramCallerID, "GetSetting", [key]);
            Assert.AreEqual("hello-world", value);

            Assert.IsNull(service.Call(MessagingServices.ProgramCallerID, "GetSetting", []));
        }
        finally
        {
            SettingsManager.Settings.TryRemove(key, out _);
        }
    }
}
