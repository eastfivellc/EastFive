namespace EastFive.Azure.Auth
{
    /// <summary>
    /// A login provider whose sign-ins must finish in the browser that started them
    /// (<see cref="SignInBrowserBinding"/>). Implemented by providers whose callback a browser
    /// reaches after the person signs in (Google, Microsoft); a provider decides per authorization,
    /// so it can exempt a sign-in the server started itself.
    /// </summary>
    public interface IBindSignInToBrowser
    {
        /// <summary>Whether <paramref name="authorization"/>'s callback must present its browser's cookie.</summary>
        bool RequiresBrowser(Authorization authorization);
    }
}
