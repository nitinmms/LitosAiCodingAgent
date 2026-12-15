using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// The voice bridge's own AWS key (docs/ReadMe_VoiceDrive.md §7, §11): the litos-voice-pc user,
/// read only from dedicated variables, the way Telegram reads only TELEGRAM_BOT_TOKEN.
///
/// It deliberately never uses the SDK's default credential chain. A PC often already has
/// AWS_ACCESS_KEY_ID set for something else (found on the first live run: a Bedrock user's key),
/// and the default chain prefers that over AWS_PROFILE, so the bridge would silently run under a
/// broader key than the two-queue one it was designed for.
/// </summary>
public static class VoiceAwsCredentials
{
    public const string AccessKeyIdVariable = "LITOS_VOICE_AWS_ACCESS_KEY_ID";
    public const string SecretAccessKeyVariable = "LITOS_VOICE_AWS_SECRET_ACCESS_KEY";
    public const string ProfileVariable = "LITOS_VOICE_AWS_PROFILE";

    /// <summary>
    /// The key pair if both key variables are set, else the named profile from the AWS credentials
    /// file, else null (the bridge is then not registered). <paramref name="getVariable"/> defaults
    /// to the process environment; tests pass their own.
    /// </summary>
    public static AWSCredentials? FromEnvironment(Func<string, string?>? getVariable = null)
    {
        getVariable ??= Environment.GetEnvironmentVariable;

        var accessKeyId = getVariable(AccessKeyIdVariable);
        var secret = getVariable(SecretAccessKeyVariable);
        if (!string.IsNullOrWhiteSpace(accessKeyId) && !string.IsNullOrWhiteSpace(secret))
            return new BasicAWSCredentials(accessKeyId.Trim(), secret.Trim());

        var profile = getVariable(ProfileVariable);
        if (!string.IsNullOrWhiteSpace(profile)
            && new CredentialProfileStoreChain().TryGetAWSCredentials(profile.Trim(), out var fromProfile))
            return fromProfile;

        return null;
    }
}
