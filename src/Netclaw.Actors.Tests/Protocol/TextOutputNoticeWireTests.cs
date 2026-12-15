// -----------------------------------------------------------------------
// <copyright file="TextOutputNoticeWireTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Netclaw.Actors.Protocol;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Protocol;

/// <summary>
/// <see cref="TextOutput.Notice"/> marks text that Netclaw wrote, such as the check-in fallback line.
/// A remote client must keep that text out of a model-only result, such as the headless JSON response. The flag
/// crosses the hub in <see cref="SessionOutputDto.Notice"/> (wire name <c>notice</c>). An absent field comes from
/// an old daemon and reads as false, so text from an old daemon stays model text.
/// </summary>
public sealed class TextOutputNoticeWireTests
{
    private static readonly SessionId Session = new("test/wire-notice");

    private static readonly JsonSerializerOptions Hub = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_flag_round_trips(bool notice)
    {
        // Planted bug: the mapper drops the flag, so a fallback line reaches a remote client as model text.
        var original = new TextOutput("I stopped after 20 min.") { SessionId = Session, Notice = notice };

        var result = Assert.IsType<TextOutput>(
            SessionOutputDtoMapper.FromDto(SessionOutputDtoMapper.ToDto(original)));

        Assert.Equal(notice, result.Notice);
        Assert.Equal("I stopped after 20 min.", result.Text);
    }

    [Fact]
    public void The_wire_name_is_notice()
    {
        var dto = SessionOutputDtoMapper.ToDto(new TextOutput("x") { SessionId = Session, Notice = true });

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(dto, Hub));

        Assert.True(json.RootElement.GetProperty("notice").GetBoolean());
    }

    [Theory]
    [InlineData("""{"type":"text","sessionId":"test/wire-notice","timestampMs":1,"text":"hi"}""")]
    [InlineData("""{"type":"text","sessionId":"test/wire-notice","timestampMs":1,"text":"hi","notice":null}""")]
    public void Text_from_an_old_daemon_has_no_field_and_reads_as_model_text(string wire)
    {
        var dto = JsonSerializer.Deserialize<SessionOutputDto>(wire, Hub)!;

        var result = Assert.IsType<TextOutput>(SessionOutputDtoMapper.FromDto(dto));

        Assert.False(result.Notice);
        Assert.Equal("hi", result.Text);
    }
}
