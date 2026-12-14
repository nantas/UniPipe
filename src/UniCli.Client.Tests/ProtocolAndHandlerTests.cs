using System;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using UniCli.Client;
using UniCli.Protocol;

namespace UniCli.Client.Tests;

public class ProtocolFramingTests
{
    [Fact]
    public void MaxMessageSize_IsSixteenMiB()
    {
        Assert.Equal(16 * 1024 * 1024, ProtocolConstants.MaxMessageSize);
    }

    [Fact]
    public void VersionInfo_MatchesBumpedVersion()
    {
        Assert.Equal("1.8.0", VersionInfo.Version);
    }

    [Fact]
    public async Task PipeClient_AcceptsResponseLargerThanOneMiB()
    {
        var pipeName = $"uc-{Guid.NewGuid().ToString("N")[..8]}";
        var largeData = new string('x', 2 * 1024 * 1024); // 2 MiB > old 1 MiB limit
        var responseObj = new CommandResponse
        {
            success = true,
            message = "ok",
            data = largeData,
            format = "json",
            serverVersion = "1.8.0"
        };
        var responseJson = JsonSerializer.Serialize(responseObj, ProtocolJsonContext.Default.CommandResponse);
        var responseBytes = Encoding.UTF8.GetBytes(responseJson);
        Assert.True(responseBytes.Length > 1024 * 1024);
        Assert.True(responseBytes.Length <= ProtocolConstants.MaxMessageSize);

        var serverTask = RunMockServerOnceAsync(pipeName, responseBytes);

        using var client = new PipeClient(pipeName);
        var connectResult = await client.ConnectAsync(timeoutMs: 5000);
        Assert.True(connectResult.IsSuccess, connectResult.IsSuccess ? "" : connectResult.ErrorValue);

        var sendResult = await client.SendCommandAsync(new CommandRequest
        {
            command = "Test.Large",
            data = "",
            clientVersion = VersionInfo.Version
        }, timeoutMs: 5000);

        await serverTask;

        Assert.True(sendResult.IsSuccess, sendResult.IsSuccess ? "" : sendResult.ErrorValue);
        Assert.Equal(largeData.Length, sendResult.SuccessValue.data.Length);
    }

    [Fact]
    public async Task PipeClient_AcceptsResponseAtExactSixteenMiBLimit()
    {
        var pipeName = $"uc-{Guid.NewGuid().ToString("N")[..8]}";
        var probeObj = new CommandResponse
        {
            success = true,
            message = "ok",
            data = "",
            format = "json",
            serverVersion = "1.8.0"
        };
        var overheadBytes = Encoding.UTF8.GetByteCount(
            JsonSerializer.Serialize(probeObj, ProtocolJsonContext.Default.CommandResponse));
        var payloadLen = ProtocolConstants.MaxMessageSize - overheadBytes;
        var exactData = new string('a', payloadLen);
        var responseObj = new CommandResponse
        {
            success = true,
            message = "ok",
            data = exactData,
            format = "json",
            serverVersion = "1.8.0"
        };
        var responseBytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(responseObj, ProtocolJsonContext.Default.CommandResponse));
        Assert.Equal(ProtocolConstants.MaxMessageSize, responseBytes.Length);

        var serverTask = RunMockServerOnceAsync(pipeName, responseBytes);

        using var client = new PipeClient(pipeName);
        var connectResult = await client.ConnectAsync(timeoutMs: 5000);
        Assert.True(connectResult.IsSuccess, connectResult.IsSuccess ? "" : connectResult.ErrorValue);

        var sendResult = await client.SendCommandAsync(new CommandRequest
        {
            command = "Test.ExactLimit",
            data = "",
            clientVersion = VersionInfo.Version
        }, timeoutMs: 5000);

        await serverTask;

        Assert.True(sendResult.IsSuccess, sendResult.IsSuccess ? "" : sendResult.ErrorValue);
        Assert.Equal(exactData.Length, sendResult.SuccessValue.data.Length);
    }

    [Fact]
    public async Task PipeClient_RejectsResponseExceedingSixteenMiB()
    {
        var pipeName = $"uc-{Guid.NewGuid().ToString("N")[..8]}";
        var oversizedLength = ProtocolConstants.MaxMessageSize + 1;

        var serverTask = RunMockServerWithHeaderLengthAsync(pipeName, oversizedLength);

        using var client = new PipeClient(pipeName);
        var connectResult = await client.ConnectAsync(timeoutMs: 5000);
        Assert.True(connectResult.IsSuccess, connectResult.IsSuccess ? "" : connectResult.ErrorValue);

        var sendResult = await client.SendCommandAsync(new CommandRequest
        {
            command = "Test.Oversized",
            data = "",
            clientVersion = VersionInfo.Version
        }, timeoutMs: 5000);

        await serverTask;

        Assert.False(sendResult.IsSuccess);
        Assert.Contains($"Invalid response length: {oversizedLength} bytes", sendResult.ErrorValue);
        Assert.Contains($"Expected: 1 to {ProtocolConstants.MaxMessageSize} bytes", sendResult.ErrorValue);
    }

    private static async Task RunMockServerOnceAsync(string pipeName, byte[] responseBytes)
    {
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        await server.WaitForConnectionAsync();
        await PerformServerHandshakeAsync(server);
        await ReadRequestFrameAsync(server);

        // Send ACK
        await server.WriteAsync(new byte[] { 0x01 });
        await server.FlushAsync();

        // Send length + body
        var lenBytes = BitConverter.GetBytes(responseBytes.Length);
        await server.WriteAsync(lenBytes);
        await server.WriteAsync(responseBytes);
        await server.FlushAsync();
    }

    private static async Task RunMockServerWithHeaderLengthAsync(string pipeName, int declaredLength)
    {
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        await server.WaitForConnectionAsync();
        await PerformServerHandshakeAsync(server);
        await ReadRequestFrameAsync(server);

        await server.WriteAsync(new byte[] { 0x01 });
        await server.FlushAsync();

        var lenBytes = BitConverter.GetBytes(declaredLength);
        await server.WriteAsync(lenBytes);
        await server.FlushAsync();
    }

    private static async Task PerformServerHandshakeAsync(NamedPipeServerStream server)
    {
        var recv = new byte[ProtocolConstants.HandshakeSize];
        await ReadExactAsync(server, recv, recv.Length);
        var send = ProtocolConstants.BuildHandshakeBuffer();
        await server.WriteAsync(send);
        await server.FlushAsync();
    }

    private static async Task ReadRequestFrameAsync(NamedPipeServerStream server)
    {
        var lenBuf = new byte[4];
        await ReadExactAsync(server, lenBuf, 4);
        var len = BitConverter.ToInt32(lenBuf, 0);
        var body = new byte[len];
        await ReadExactAsync(server, body, len);
    }

    private static async Task ReadExactAsync(NamedPipeServerStream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer, total, count - total);
            if (read == 0)
                throw new EndOfStreamException();
            total += read;
        }
    }
}

public class CompileAndImportArgumentTests
{
    [Fact]
    public void CompileArgs_DefaultAndIncludeWarnings_BuildExpectedJson()
    {
        var fields = new[]
        {
            new CommandFieldInfo { name = "includeWarnings", type = "bool", defaultValue = "" }
        };

        var emptyPairs = ArgumentParser.ParseKeyValueArgs(Array.Empty<string>());
        var emptyJson = ArgumentParser.BuildJsonFromKeyValues(emptyPairs, fields);
        Assert.Equal("{}", emptyJson);

        var flagPairs = ArgumentParser.ParseKeyValueArgs(new[] { "--includeWarnings" });
        var flagJson = ArgumentParser.BuildJsonFromKeyValues(flagPairs, fields);
        using var doc = JsonDocument.Parse(flagJson);
        Assert.True(doc.RootElement.GetProperty("includeWarnings").GetBoolean());

        var explicitFalsePairs = ArgumentParser.ParseKeyValueArgs(new[] { "--includeWarnings", "false" });
        var explicitFalseJson = ArgumentParser.BuildJsonFromKeyValues(explicitFalsePairs, fields);
        using var docFalse = JsonDocument.Parse(explicitFalseJson);
        Assert.False(docFalse.RootElement.GetProperty("includeWarnings").GetBoolean());
    }

    [Fact]
    public void AssetImportArgs_SinglePathAndBatchPaths_BuildExpectedJson()
    {
        var fields = new[]
        {
            new CommandFieldInfo { name = "path", type = "string", defaultValue = "" },
            new CommandFieldInfo { name = "paths", type = "string[]", defaultValue = "" },
            new CommandFieldInfo { name = "forceUpdate", type = "bool", defaultValue = "" }
        };

        var barePathsPairs = ArgumentParser.ParseKeyValueArgs(new[] { "--paths" });
        var barePathsJson = ArgumentParser.BuildJsonFromKeyValues(barePathsPairs, fields);
        Assert.Equal("{\"paths\":[]}", barePathsJson);

        var singlePairs = ArgumentParser.ParseKeyValueArgs(new[] { "--path", "Assets/Foo.cs" });
        var singleJson = ArgumentParser.BuildJsonFromKeyValues(singlePairs, fields);
        using (var doc = JsonDocument.Parse(singleJson))
        {
            Assert.Equal("Assets/Foo.cs", doc.RootElement.GetProperty("path").GetString());
            Assert.False(doc.RootElement.TryGetProperty("paths", out _));
        }

        var batchPairs = ArgumentParser.ParseKeyValueArgs(new[]
        {
            "--paths", "Assets/A.cs",
            "--paths", "Assets/B.cs",
            "--forceUpdate"
        });
        var batchJson = ArgumentParser.BuildJsonFromKeyValues(batchPairs, fields);
        using (var doc = JsonDocument.Parse(batchJson))
        {
            var paths = doc.RootElement.GetProperty("paths");
            Assert.Equal(JsonValueKind.Array, paths.ValueKind);
            Assert.Equal(2, paths.GetArrayLength());
            Assert.Equal("Assets/A.cs", paths[0].GetString());
            Assert.Equal("Assets/B.cs", paths[1].GetString());
            Assert.True(doc.RootElement.GetProperty("forceUpdate").GetBoolean());
        }
    }
}
