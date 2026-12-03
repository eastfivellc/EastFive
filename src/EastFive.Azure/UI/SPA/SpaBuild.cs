using EastFive.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace EastFive.Azure.Spa
{
    public class SpaBuild
    {
        public double buildTimeInSeconds;
        public Route[] routes;

        public MimeType[] mimeTypes;
    }

    public struct Route
    {
        public string routePrefix;
        public string contentPath;
        public string defaultFile;
        public string indexFile;

        /// <summary>
        /// Whether this route claims <paramref name="requestPath"/>. The prefix matches on a
        /// path-segment boundary, case-insensitively: the path equals the prefix (ignoring a
        /// trailing slash on either) or continues with <c>/</c> after it, so <c>/signin</c>
        /// claims <c>/signin/assets/a.js</c> but not <c>/signing</c>. A prefix of <c>/</c>
        /// claims every path. The <c>*</c> default route is never matched here; the handler
        /// falls back to it separately.
        /// </summary>
        internal bool Matches(string requestPath)
        {
            if (routePrefix.IsDefaultNullOrEmpty() || requestPath.IsDefaultNullOrEmpty())
                return false;
            var prefix = routePrefix.TrimEnd('/');
            if (!requestPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
            return requestPath.Length == prefix.Length
                || requestPath[prefix.Length] == '/';
        }

        internal string ResolveRoute(string requestPath)
        {
            var route = this;
            // A prefix with a trailing slash (/admin/) also matches the bare path (/admin),
            // which is shorter than the prefix and resolves to the index file.
            var subPath = requestPath.Length <= route.routePrefix.Length
                ? string.Empty
                : requestPath.Substring(route.routePrefix.Length);
            if (subPath.IsDefaultNullOrEmpty())
                return route.indexFile;
            if (subPath == "/")
                return route.indexFile;
            return $"{route.contentPath}{subPath}";
        }

        internal string ResolveLocation(string filePath)
        {
            var route = this;
            var subPath = filePath.Substring(route.contentPath.Length);
            if (subPath.IsDefaultNullOrEmpty())
                return filePath.Split('/').Last();
            if (subPath == "/")
                return route.indexFile.Split('/').Last();
            return $"{route.routePrefix.TrimEnd('/')}/{subPath.TrimStart('/')}";
        }
    }

    public struct MimeType
    {
        public string extension;
        public string mimeType;
    }
}
