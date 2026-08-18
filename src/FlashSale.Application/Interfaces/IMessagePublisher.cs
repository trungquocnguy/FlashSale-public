using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FlashSale.Application.Interfaces;

public interface IMessagePublisher
{
    Task PublishAsync<TMessage>(
        TMessage message,
        CancellationToken cancellationToken = default)
        where TMessage : class;
}