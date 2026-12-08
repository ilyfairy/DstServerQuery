using SteamKit2;
using SteamKit2.Authentication;

namespace SteamDownloader;

public partial class SteamSession
{
    /// <summary>
    /// 管理用户登录, 无需重新登录
    /// </summary>
    public class SteamAuthentication
    {
        private readonly SteamSession steam;

        /// <summary>
        /// 是否是登录状态
        /// </summary>
        public bool Logged => steam._steamUser.SteamID is not null;
        public string? AccessToken { get; private set; }

        /// <summary>
        /// 单次登录请求等待结果的超时时间
        /// </summary>
        public TimeSpan LoginTimeout { get; set; } = TimeSpan.FromSeconds(30);

        private bool isAnonymous;
        private string? username;

        public SteamAuthentication(SteamSession steamSession)
        {
            this.steam = steamSession;

            steamSession.CallbackManager.Subscribe<SteamUser.LoggedOnCallback>(v =>
            {
                steamSession._connectionLoginResult = v.Result;
            });
            steamSession.CallbackManager.Subscribe<SteamUser.LoggedOffCallback>(v =>
            {
                steamSession._connectionLoginResult = v.Result;
            });
        }

        /// <summary>
        /// 匿名登录
        /// </summary>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public async Task LoginAnonymousAsync(CancellationToken cancellationToken = default)
        {
            if (Logged)
                return;

            await steam._loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Logged) // 等锁期间可能已被其他调用者登录
                    return;

                await LogOnWithRetryAsync(() => steam._steamUser.LogOnAnonymous(), cancellationToken).ConfigureAwait(false);
                AccessToken = null;
                isAnonymous = true;
            }
            finally
            {
                steam._loginLock.Release();
            }
        }

        /// <summary>
        /// 登录
        /// </summary>
        /// <param name="username">用户名</param>
        /// <param name="password">密码</param>
        /// <param name="shouldRememberPassword">是否记住密码(在此之后可以用AccessToken登录)</param>
        /// <returns></returns>
        public async Task LoginAsync(string username, string password, bool shouldRememberPassword, CancellationToken cancellationToken = default)
        {
            if (Logged)
                return;

            await steam._loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Logged)
                    return;

                await steam.ConnectWithoutLockAsync(cancellationToken).ConfigureAwait(false);

                var authSession = await steam.SteamClient.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails()
                {
                    Username = username,
                    Password = password,
                    IsPersistentSession = shouldRememberPassword,
                    Authenticator = new UserConsoleAuthenticator(),
                }).ConfigureAwait(false);

                var result = await authSession.PollingWaitForResultAsync(cancellationToken).ConfigureAwait(false);

                await LogOnWithRetryAsync(() => steam._steamUser.LogOn(new SteamUser.LogOnDetails()
                {
                    Username = result.AccountName,
                    Password = null,
                    AccessToken = result.RefreshToken,
                    ShouldRememberPassword = shouldRememberPassword,
                }), cancellationToken).ConfigureAwait(false);

                AccessToken = result.RefreshToken;
                this.username = result.AccountName;
                isAnonymous = false;
            }
            finally
            {
                steam._loginLock.Release();
            }
        }

        public async Task LoginFromAccessTokenAsync(string username, string accessToken, CancellationToken cancellationToken = default)
        {
            if (Logged)
                return;

            await steam._loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Logged)
                    return;

                await LogOnWithRetryAsync(() => steam._steamUser.LogOn(new SteamUser.LogOnDetails()
                {
                    Username = username,
                    Password = null,
                    AccessToken = accessToken,
                    ShouldRememberPassword = true,
                }), cancellationToken).ConfigureAwait(false);

                AccessToken = accessToken;
                this.username = username;
                isAnonymous = false;
            }
            finally
            {
                steam._loginLock.Release();
            }
        }

        public async Task EnsureLoginAsync(CancellationToken cancellationToken = default)
        {
            if (Logged)
                return;

            if (isAnonymous)
            {
                await LoginAnonymousAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (username is null || AccessToken is null)
                    throw new ConnectionException("请先登录");

                await LoginFromAccessTokenAsync(username, AccessToken, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 连接并发送登录请求, 临时性错误(换CM/服务不可用/断线/超时)最多重试3次, 其他错误直接抛出<br/>
        /// 调用方需持有<see cref="_loginLock"/>
        /// </summary>
        private async Task LogOnWithRetryAsync(Action logOn, CancellationToken cancellationToken)
        {
            const int maxAttempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                await steam.ConnectWithoutLockAsync(cancellationToken).ConfigureAwait(false);

                steam._connectionLoginResult = EResult.Invalid;
                logOn();
                var result = WaitForLoginResult(cancellationToken);

                if (result is EResult.OK)
                    return;

                bool retryable = result is EResult.TryAnotherCM or EResult.ServiceUnavailable or EResult.NoConnection or EResult.Timeout;
                if (!retryable || attempt >= maxAttempts)
                    throw new ConnectionException($"登录失败: {result}");

                steam.Disconnect(); // 断开后重新连接, Connect会换一个CM服务器
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <returns>登录结果, 连接断开返回NoConnection, 超时返回Timeout</returns>
        private EResult WaitForLoginResult(CancellationToken cancellationToken)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(LoginTimeout);
            try
            {
                while (steam._connectionLoginResult is EResult.Invalid)
                {
                    if (steam.SteamClient.IsConnected is false)
                    {
                        steam.EnsureRunAllCallbacks(); // 断开前可能已经收到登录结果
                        return steam._connectionLoginResult is EResult.Invalid ? EResult.NoConnection : steam._connectionLoginResult;
                    }
                    steam.RunWaitAllCallbacks(timeoutCts.Token);
                }
                return steam._connectionLoginResult;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return EResult.Timeout;
            }
        }
    }

}
