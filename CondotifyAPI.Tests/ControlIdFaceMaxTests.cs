using System.Net;
using System.Text.Json;
using CondotifyAPI.Domain.Models.Equipments;
using CondotifyAPI.Domain.Enums.Resident;
using CondotifyAPI.Services.AccessControl;
using CondotifyAPI.Services.Security;
using CondotifyAPI.Controllers;
using Moq;

namespace CondotifyAPI.Tests;

public sealed class ControlIdFaceMaxTests
{
    private static readonly AccessControlDevice Device = new() { Type = DeviceTypeEnum.IdFaceMax, IPAddress = "fixture.invalid" };

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"success":false}""")]
    [InlineData("""{"success":true}""")]
    [InlineData("""{"results":[{"user_id":99,"success":true}]}""")]
    [InlineData("""{"results":[{"user_id":42,"success":false,"errors":[{"code":2,"message":"Face not detected"}]}]}""")]
    public async Task UnconfirmedUpload_KeepsUserForRetryWithoutReportingSync(string reply)
    {
        var result = await SendPhoto(new Terminal { Reply = reply });
        Assert.False(result.Success);
        Assert.Equal("42", result.ExternalUserId);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Theory]
    [InlineData(42, 0L)]
    [InlineData(42, 123L)]
    [InlineData(43, null)]
    public async Task MissingStaleOrWrongUserImage_IsNotSynchronized(int id, long? timestamp)
    {
        var result = await SendPhoto(new Terminal { SavedId = id, SavedTimestamp = timestamp });
        Assert.False(result.Success);
        Assert.Equal("42", result.ExternalUserId);
    }

    [Fact]
    public async Task PrivacyMode_ConfirmsEnrollmentWithoutRequiringRetentionOfThePhoto()
    {
        var result = await SendPhoto(new Terminal { SavedTimestamp = 0, KeepUserImage = "0" });
        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("Gravação da foto", result.Message);
    }

    [Fact]
    public async Task RejectedPhoto_DoesNotLeakRawResponseIntoAuditMessage()
    {
        var result = await SendPhoto(new Terminal { Reply = "bad response AQID" });
        Assert.False(result.Success);
        Assert.DoesNotContain("AQID", result.Message);
    }

    [Fact]
    public void SuccessfulValidityChange_DoesNotClearPendingFaceUpload()
    {
        var retry = DateTime.UtcNow.AddMinutes(1);
        var binding = new ResidentAccessDeviceDTO { DeviceType = DeviceTypeEnum.IdFaceMax, NextAttemptAt = retry };
        CredentialManagementController.UpdateStatusBinding(binding, AccessCredentialTypeEnum.Face,
            CredentialOperationResult.Ok("42", "face", "Ativada"));
        Assert.False(binding.IsSynced);
        Assert.Equal(retry, binding.NextAttemptAt);
    }

    [Fact]
    public async Task RetryWithoutUpload_ResolvesTheResidentsStoredPhotoInTheSameLicense()
    {
        var licenseId = Guid.NewGuid();
        var store = new Mock<IPrivateMediaStore>(MockBehavior.Strict);
        store.Setup(x => x.ResolveDataUriAsync(licenseId, "resident-photo", CancellationToken.None))
            .ReturnsAsync("data:image/jpeg;base64,AQID");
        var photo = await CredentialManagementController.ResolveRestorePhotoAsync(
            store.Object, licenseId, null, "resident-photo", CancellationToken.None);
        Assert.Equal("data:image/jpeg;base64,AQID", photo);
    }

    [Fact]
    public async Task ExplicitRetryPhoto_TakesPriorityOverStoredImage()
    {
        var photo = await CredentialManagementController.ResolveRestorePhotoAsync(
            Mock.Of<IPrivateMediaStore>(), Guid.NewGuid(), "AQID", "resident-photo", CancellationToken.None);
        Assert.Equal("AQID", photo);
    }

    [Fact]
    public async Task DuplicateRejection_ProvidesActionableReasonWithoutExposingAnotherUser()
    {
        var result = await SendPhoto(new Terminal
        {
            Reply = """{"results":[{"user_id":42,"success":false,"errors":[{"code":3,"message":"Face exists","info":{"match_user_id":87654}}]}]}"""
        });
        Assert.False(result.Success);
        Assert.Contains("já cadastrado", result.Message);
        Assert.DoesNotContain("87654", result.Message);
    }

    [Fact]
    public async Task StoredImageForCorrectUser_IsConfirmedWithDuplicateDetection()
    {
        var terminal = new Terminal();
        var result = await SendPhoto(terminal);
        Assert.True(result.Success, result.Message);
        Assert.True(terminal.CheckDuplicates);
        Assert.Equal("42", result.ExternalUserId);
    }

    [Fact]
    public async Task UnknownPersonEvent_IsDistinguishedFromDeniedAccess()
    {
        var events = await new ControlIdAccessControlDriver(new Terminal()).GetAccessEventsAsync(Device, 2);
        var unknown = events.Single(x => x.ExternalId == "1");
        Assert.Equal("Não identificado", unknown.Event);
        Assert.False(unknown.Authorized);
        Assert.Null(unknown.ExternalUserId);
        Assert.Null(unknown.Credential);
        Assert.Equal("Acesso negado", events.Single(x => x.ExternalId == "2").Event);
    }

    private static Task<CredentialOperationResult> SendPhoto(Terminal terminal) =>
        new ControlIdAccessControlDriver(terminal).UpsertCredentialAsync(Device,
            new(Guid.NewGuid(), "Teste", "123", AccessCredentialTypeEnum.Face, "face",
                "data:image/jpeg;base64,AQID", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1), true));

    private sealed class Terminal : HttpMessageHandler, IHttpClientFactory
    {
        public string Reply { get; init; } = """{"results":[{"user_id":42,"success":true}]}""";
        public int SavedId { get; init; } = 42;
        public long? SavedTimestamp { get; init; }
        public string KeepUserImage { get; init; } = "1";
        private long _timestamp;
        public bool CheckDuplicates { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var payload = doc.RootElement;
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/login.fcgi" => """{"session":"test"}""",
                "/get_configuration.fcgi" when payload.TryGetProperty("general", out _) =>
                    JsonSerializer.Serialize(new { general = new { keep_user_image = KeepUserImage } }),
                "/get_configuration.fcgi" => JsonSerializer.Serialize(new { ntp = new { enabled = "1", timezone = AccessControlDeviceTimeZone.ControlIdNtpTimeZone() } }),
                "/create_objects.fcgi" => """{"ids":[42]}""",
                "/modify_objects.fcgi" => """{"changes":1}""",
                "/user_set_image_list.fcgi" => Store(payload),
                "/load_objects.fcgi" when payload.GetProperty("object").GetString() == "users" =>
                    JsonSerializer.Serialize(new { users = new[] { new { id = SavedId, image_timestamp = SavedTimestamp ?? _timestamp } } }),
                "/load_objects.fcgi" => """{"access_logs":[{"id":1,"event":3,"user_id":0,"card_value":0},{"id":2,"event":6,"user_id":42}]}""",
                _ => throw new InvalidOperationException("Unexpected device operation")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }

        private string Store(JsonElement payload)
        {
            var image = payload.GetProperty("user_images")[0];
            _timestamp = image.GetProperty("timestamp").GetInt64();
            CheckDuplicates = payload.GetProperty("match").GetBoolean();
            return Reply;
        }
    }
}
