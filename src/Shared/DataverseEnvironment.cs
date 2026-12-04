using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;

namespace Itsum.Shared
{
    internal static class DataverseConnections
    {
        /// <summary>
        /// Replaceable for tests: opens the connection of an XrmToolBox connection (blocking).
        /// Note: even reading <see cref="ConnectionDetail.ServiceClient"/> connects (synchronously) when it is not connected yet.
        /// </summary>
        internal static Func<ConnectionDetail, IOrganizationService> Open = detail => detail.ServiceClient ?? detail.GetCrmServiceClient(false);

        /// <summary>
        /// Connects an additional environment without blocking XrmToolBox: signing in can take many seconds
        /// (or show a sign-in window), so it runs on its own STA thread. Never read <c>detail.ServiceClient</c>
        /// on the UI thread – the property itself connects.
        /// </summary>
        public static Task<IOrganizationService> ConnectAsync(ConnectionDetail detail)
        {
            var result = new TaskCompletionSource<IOrganizationService>();
            var thread = new Thread(() =>
            {
                try
                {
                    result.SetResult(Open(detail));
                }
                catch (Exception ex)
                {
                    result.SetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = "Connect " + detail?.ConnectionName
            };
            thread.SetApartmentState(ApartmentState.STA); // a sign-in window needs STA
            thread.Start();
            return result.Task;
        }
    }

    /// <summary>One connected environment (XrmToolBox connection + service).</summary>
    internal sealed class DataverseEnvironment
    {
        public DataverseEnvironment(ConnectionDetail detail, IOrganizationService service, bool isPrimary)
        {
            Detail = detail;
            Service = service;
            IsPrimary = isPrimary;
        }

        public ConnectionDetail Detail { get; }
        public IOrganizationService Service { get; }
        public bool IsPrimary { get; }

        /// <summary>Filled when the environment is loaded.</summary>
        public EnvLanguages Languages { get; set; }

        public string Name => string.IsNullOrWhiteSpace(Detail?.ConnectionName) ? Detail?.OrganizationFriendlyName ?? "?" : Detail.ConnectionName;
        public string Url => Detail?.WebApplicationUrl ?? Detail?.OriginalUrl ?? string.Empty;
        public Color? Color => Detail?.EnvironmentColor;

        /// <summary>Heuristic for an extra warning before saving.</summary>
        public bool LooksLikeProduction
        {
            get
            {
                var text = (Name + " " + Detail?.EnvironmentText).ToLowerInvariant();
                return text.Contains("prod") || text.Contains("live") || text.Contains("prd");
            }
        }

        public override string ToString() => Name;
    }
}
