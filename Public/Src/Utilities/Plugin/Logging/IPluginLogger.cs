// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;

namespace BuildXL.Plugin
{
    /// <summary>
    /// Logger used by plugin clients and servers.
    /// </summary>
    public interface IPluginLogger
    {
        /// <nodoc />
        void Debug(string message);

        /// <nodoc />
        void Debug(string format, params object[] formatArgs);

        /// <nodoc />
        void Info(string message);

        /// <nodoc />
        void Info(string format, params object[] formatArgs);

        /// <nodoc />
        void Warning(string message);

        /// <nodoc />
        void Warning(string format, params object[] formatArgs);

        /// <nodoc />
        void Warning(Exception exception, string message);

        /// <nodoc />
        void Error(string message);

        /// <nodoc />
        void Error(string format, params object[] formatArgs);

        /// <nodoc />
        void Error(Exception exception, string message);

        /// <nodoc />
        IPluginLogger ForType<T>();
    }
}