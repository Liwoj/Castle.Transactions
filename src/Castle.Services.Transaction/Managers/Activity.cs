#region License
// Copyright 2004-2024 Castle Project - https://www.castleproject.org/
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
#endregion

namespace Castle.Services.Transaction
{
    using System;
    using System.Threading;

    [Serializable]
    public class Activity : MarshalByRefObject
    {
        // Each execution context has its own stack head. A captured frame shares
        // its lifetime with the creating scope, even after the context was copied.
        [Serializable]
        private sealed class Frame(ITransaction transaction, Frame? parent)
        {
            private ITransaction? _transaction = transaction;
            public readonly Frame? Parent = parent;

            public ITransaction? Transaction => Volatile.Read(ref _transaction);

            public ITransaction Retire() =>
                Interlocked.Exchange(ref _transaction, null) ?? throw new InvalidOperationException("Transaction already removed.");
        }

        [NonSerialized]
        private readonly AsyncLocal<Frame?>? _flow;
        private Frame? _top;
        private readonly Guid _id = Guid.NewGuid();

        public Activity() { }

        internal Activity(bool flowAsync)
        {
            if (flowAsync) _flow = new AsyncLocal<Frame?>();
        }

        private Frame? Top
        {
            get
            {
                var frame = _flow == null ? _top : _flow.Value;
                while (frame != null && frame.Transaction == null)
                {
                    frame = frame.Parent;
                }

                return frame;
            }
            set
            {
                if (_flow == null) _top = value;
                else _flow.Value = value;
            }
        }

        public ITransaction? CurrentTransaction => Top?.Transaction;

        public void Push(ITransaction transaction)
        {
            Top = new Frame(transaction, Top);
        }

        public ITransaction Pop()
        {
            var frame = Top ?? throw new InvalidOperationException("Stack empty.");
            var transaction = frame.Retire();
            Top = frame.Parent;
            return transaction;
        }

        public override bool Equals(object? obj)
        {
            if (this == obj)
            {
                return true;
            }

            if (obj is not Activity activity)
            {
                return false;
            }

            return Equals(_id, activity._id);
        }

        public override int GetHashCode()
        {
            return _id.GetHashCode();
        }
    }
}
