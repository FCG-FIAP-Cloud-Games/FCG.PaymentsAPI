# 💳 FCG.PaymentsAPI

Microsserviço responsável pelo domínio financeiro da plataforma **FIAP Cloud Games (FCG)**.

O `FCG.PaymentsAPI` é responsável pelo recebimento, processamento e gerenciamento dos pagamentos associados aos pedidos realizados na plataforma.

Desenvolvido em **.NET 8**, utiliza arquitetura orientada a eventos para consumir pedidos via RabbitMQ/MassTransit (padrão da Fase 2) ou AWS SNS/SQS (opcional na Fase 3), processar transações financeiras, persistir seus resultados e comunicar os demais microsserviços por meio de eventos.

O serviço prioriza independência entre domínios, consistência dos dados, idempotência e tolerância a falhas.

---

## 📌 Responsabilidades

As principais responsabilidades do PaymentsAPI são:

- **Recebimento de pedidos:** consumo de `OrderPlacedEvent` do CatalogAPI pelo transporte selecionado.
- **Criação de pagamentos:** criação de registros financeiros associados aos pedidos recebidos.
- **Processamento financeiro:** determinação do resultado da transação.
- **Controle de tentativas:** registro do histórico de processamento dos pagamentos.
- **Idempotência:** prevenção de pagamentos duplicados para um mesmo pedido.
- **Auditoria:** controle dos eventos recebidos e publicados através dos padrões Inbox e Outbox.
- **Comunicação entre microsserviços:** publicação de `PaymentProcessedEvent` com o resultado financeiro.

O PaymentsAPI não é responsável pelo gerenciamento de usuários, catálogo de jogos, pedidos, biblioteca ou notificações.

Cada domínio permanece sob responsabilidade de seu respectivo microsserviço.

---

## 🏗️ Arquitetura

O projeto utiliza **Clean Architecture**, com separação de responsabilidades em quatro camadas.

```text
FCG.PaymentsAPI/
│
├── src/
│   ├── FCG.Payments.Api/
│   │
│   ├── FCG.Payments.Application/
│   │
│   ├── FCG.Payments.Domain/
│   │
│   └── FCG.Payments.Infrastructure/
│
├── tests/
│   ├── FCG.Payments.UnitTests/
│   │
│   ├── FCG.Payments.IntegrationTests/
│   └── pay08/
├── docs/
│
├── FCG.Payments.sln
├── Dockerfile
└── README.md
```

### Responsabilidade das camadas

| Camada | Responsabilidade |
|---|---|
| API | Host HTTP, configuração, injeção de dependências, endpoints operacionais e adaptadores de mensageria. |
| Application | Casos de uso, orquestração do processamento e abstrações. |
| Domain | Entidades financeiras, regras de negócio e transições de estado. |
| Infrastructure | Entity Framework Core, PostgreSQL, repositórios, Inbox e Outbox. |

### Direção das dependências

```text
API
 ├── Application
 └── Infrastructure
       ├── Application
       └── Domain

Application
 └── Domain

Domain
 └── Sem dependências das demais camadas
```

Essa organização mantém as regras de negócio independentes dos detalhes de infraestrutura e comunicação externa.

---

## 🔄 Comunicação entre microsserviços

A comunicação é assíncrona. O serviço seleciona um transporte na inicialização e usa a mesma lógica financeira para ambos.

### Eventos utilizados

| Evento | Origem | Destino | Finalidade |
|---|---|---|---|
| `OrderPlacedEvent` | CatalogAPI | PaymentsAPI | Solicitar o processamento financeiro de um pedido. |
| `PaymentProcessedEvent` | PaymentsAPI | CatalogAPI | Comunicar o resultado do pagamento. |
| `PaymentProcessedEvent` | PaymentsAPI | NotificationsAPI | Permitir o processamento de notificações relacionadas ao pagamento. |

### Fluxo AWS da Fase 3

O diagrama mostra a integração prevista. O [laboratório local](tests/pay08/README.md) substitui o produtor e os consumidores externos por um gerador de pedidos e uma fila de resultados, com SNS e SQS no Moto Server.

```mermaid
flowchart TD
    C[CatalogAPI] --> A[SNS OrderPlacedEvent]
    A -->|JSON direto| Q[SQS de pedidos]
    Q -->|ReceiveMessage| P[PaymentsAPI]
    Q -->|RedrivePolicy| D[DLQ de pedidos]
    P --> DB[(PostgreSQL)]
    subgraph Banco["Persistência local"]
        DB --> I[Inbox e pagamento]
        DB --> O[Decisão, tentativa e Transactional Outbox]
    end
    O --> W[Dispatcher da PaymentsAPI]
    W -->|Publish| S[SNS PaymentProcessedEvent]
    S --> F[Filas dos consumidores]
    F --> E[CatalogAPI e NotificationsAPI]
```

1. O consumidor lê um pedido por vez. A primeira transação grava a Inbox e cria ou recupera o pagamento.
2. A segunda grava a decisão, a tentativa financeira e a Outbox. Uma reentrega pode retomar um pagamento `Pending` entre essas transações.
3. Após o processamento bem-sucedido, o consumidor chama `DeleteMessage` com o recibo da entrega. A exclusão independe da publicação posterior no SNS.
4. O dispatcher publica o evento persistido. Exige HTTP 200 e `MessageId` preenchido para registrar `PublishedAt`. Essa confirmação indica aceite pelo SNS. A entrega aos consumidores é outra etapa.

### Contratos JSON v1

Exemplos independentes para o mesmo pedido. O corpo SQS contém o próprio `OrderPlacedEvent`, sem o envelope de notificação do SNS.

```json
{
  "eventId": "11111111-1111-4111-8111-111111111111",
  "correlationId": "22222222-2222-4222-8222-222222222222",
  "occurredAt": "2026-10-18T15:30:00.123-03:00",
  "version": 1,
  "orderId": "33333333-3333-4333-8333-333333333333",
  "userId": "44444444-4444-4444-8444-444444444444",
  "gameId": "55555555-5555-4555-8555-555555555555",
  "price": 100.0001,
  "currency": "BRL"
}
```

A entrada requer UUIDs não vazios, data preenchida, versão positiva, preço positivo e moeda com três letras ASCII. A versão usada aqui é 1. O validador aceita outras versões positivas.

O SNS recebe `PaymentProcessedEvent` em camelCase, sem envelope MassTransit. O resultado tem `eventId` próprio, preserva `correlationId` e identifica o pagamento. Datas usam ISO 8601 com fuso, valores decimais são números JSON. Com limite 100, o pedido acima resulta em `Rejected`. Um pedido de 49.90 resulta em `Approved`.

```json
{
  "eventId": "66666666-6666-4666-8666-666666666666",
  "correlationId": "22222222-2222-4222-8222-222222222222",
  "occurredAt": "2026-10-18T18:30:01Z",
  "version": 1,
  "paymentId": "77777777-7777-4777-8777-777777777777",
  "orderId": "33333333-3333-4333-8333-333333333333",
  "userId": "44444444-4444-4444-8444-444444444444",
  "gameId": "55555555-5555-4555-8555-555555555555",
  "amount": 100.0001,
  "currency": "BRL",
  "status": "Rejected"
}
```

### Fluxo RabbitMQ da Fase 2 (padrão)

O endpoint `payments-order-placed` aceita JSON direto no exchange `OrderPlacedEvent`. A saída usa o exchange `PaymentProcessedEvent` e mantém o envelope MassTransit com os tipos de mensagem esperados pelos consumidores.

```mermaid
flowchart TD
    A[Cliente realiza uma compra] --> B[CatalogAPI cria o pedido]
    B --> C[Publicação de OrderPlacedEvent]
    C --> D[RabbitMQ]
    D --> E[PaymentsAPI Consumer]
    E --> F[Inbox: valida idempotência]
    F --> G[Criar ou recuperar pagamento]
    G --> H[Processamento financeiro]
    H --> I[Registrar PaymentAttempt]
    I --> J[Persistir pagamento e Outbox]
    J --> K[Outbox Dispatcher]
    K --> L[RabbitMQ]
    L --> M[CatalogAPI]
    L --> N[NotificationsAPI]
```

### Etapas do fluxo RabbitMQ

1. O CatalogAPI registra um novo pedido.
2. O evento `OrderPlacedEvent` é publicado no RabbitMQ.
3. O PaymentsAPI recebe o evento através do consumer MassTransit.
4. A Inbox verifica se o evento já foi processado.
5. O pagamento é criado ou recuperado, evitando duplicidade.
6. O processamento financeiro determina o resultado.
7. A tentativa e o resultado são persistidos no PostgreSQL.
8. O evento `PaymentProcessedEvent` é armazenado na Outbox.
9. O Outbox Dispatcher publica o evento no RabbitMQ.
10. CatalogAPI e NotificationsAPI recebem o resultado.

---

## 💰 Processamento financeiro

Atualmente, o projeto utiliza um mecanismo de simulação determinística de pagamentos.

A aprovação ou rejeição é definida através de um limite configurável.

**Configuração padrão:**

```json
{
  "PaymentSimulation": {
    "ApprovalLimit": 100.00
  }
}
```

### Regras de processamento

| Condição | Resultado |
|---|---|
| Valor menor ou igual ao limite | `Approved` |
| Valor superior ao limite | `Rejected` |

Exemplo considerando um limite de R$ 100,00:

| Pedido | Valor | Resultado |
|---|---:|---|
| Pedido A | R$ 49,90 | Approved |
| Pedido B | R$ 149,90 | Rejected |

A decisão financeira e o registro de `PaymentAttempt` são persistidos conjuntamente.

Pagamentos que já atingiram um estado terminal não são reprocessados e não geram novas tentativas.

> **Importante:** o mecanismo atual é uma simulação financeira. Não existe integração com operadoras de cartão, instituições bancárias ou gateways de pagamento reais.

---

## 🛡️ Confiabilidade e consistência

O projeto utiliza padrões arquiteturais para aumentar a confiabilidade do processamento distribuído.

### Transactional Inbox

Responsável pelo controle das mensagens recebidas.

- Identificação dos eventos através do `EventId`.
- Unicidade por consumidor e evento.
- Prevenção de processamento duplicado.
- Persistência da Inbox e do pagamento na mesma transação local.

Além disso, o `OrderId` possui restrição de unicidade, impedindo a criação de múltiplos pagamentos lógicos para um mesmo pedido.

### Transactional Outbox

Responsável por garantir a publicação confiável dos eventos de saída.

- Registro dos eventos na mesma transação do processamento financeiro.
- Persistência dos eventos até sua publicação.
- Publicação posterior através do Outbox Dispatcher.
- Redução do risco de inconsistência entre o estado financeiro e a comunicação com os demais microsserviços.

### Transações locais

O processamento utiliza transações no PostgreSQL para manter a consistência entre os registros financeiros e os mecanismos de controle de mensagens.

### Lease, retentativas e recuperação

- **Outbox** — o dispatcher reserva cada registro por 120 s (lease fixo). Enquanto a reserva está ativa, outra instância não pode reivindicá-lo. Se o processo parar, a expiração permite retomada. Após falha, o intervalo padrão cresce de 1, 2, 4, 8, 16 e 32 s até 60 s, sem limite de tentativas do dispatcher. O instante efetivo depende do polling. A republicação conserva o `EventId`.
- **RabbitMQ** — o MassTransit tenta novamente após 1, 5 e 15 s. `InvalidOrderPlacedEventException` pula essas retentativas. Mensagens com falha definitiva seguem para `payments-order-placed_error`.
- **SQS** — a espera longa por mensagens e o atraso após falha de `ReceiveMessage` são independentes. O *visibility timeout* oculta a entrega durante o processamento. A API não renova esse prazo. Dimensione-o para cobrir processamento e exclusão. Mensagens inválidas ou com falha ficam sem exclusão e podem reaparecer.
- **Dead Letter Queue (DLQ)** — a política de redrive da fila de origem move mensagens que ultrapassam o limite de recebimentos. A API não publica diretamente na DLQ. Investigue a causa e reconcilie os IDs com o banco antes de reprocessar. Consulte o [procedimento de recuperação](tests/pay08/README.md).

### Limitações de entrega e idempotência

Pode haver duas publicações se o lease expirar durante um envio ou se o processo parar entre o aceite pelo broker e a gravação de `PublishedAt`. Os consumidores devem deduplicar pelo `EventId` de saída. Falhas de concorrência por unicidade podem exigir reentrega.

A Inbox identifica o evento por consumidor e `EventId`. O pagamento é único por `OrderId`. Duplicatas com conteúdo divergente não geram uma comparação campo a campo nem um alerta de conflito. O pagamento existente conserva os dados originais. Investigue divergências por `EventId`, `OrderId` e `CorrelationId` antes de qualquer replay.

---

## 🗄️ Banco de dados

O serviço utiliza PostgreSQL como banco de dados exclusivo do domínio financeiro.

A persistência é realizada através de:

- Entity Framework Core.
- Migrations para versionamento do schema.
- Repositórios.
- Inbox e Outbox persistentes.

### Principais estruturas

| Estrutura | Finalidade |
|---|---|
| Payment | Armazenar os pagamentos associados aos pedidos. |
| PaymentAttempt | Registrar as tentativas de processamento financeiro. |
| Inbox | Controlar os eventos recebidos e processados. |
| Outbox | Armazenar os eventos pendentes de publicação. |

O PaymentsAPI não cria chaves estrangeiras para entidades pertencentes a outros microsserviços.

Os identificadores externos são armazenados como referências, preservando a independência entre os domínios.

---

## 🧰 Tecnologias utilizadas

| Tecnologia | Finalidade |
|---|---|
| C# | Linguagem de programação. |
| .NET 8 | Plataforma de desenvolvimento. |
| ASP.NET Core | Host da aplicação. |
| Entity Framework Core | ORM e persistência. |
| PostgreSQL | Banco de dados relacional. |
| RabbitMQ | Broker padrão da Fase 2. |
| AWS SDK para .NET v4 | Clientes Amazon SQS e Amazon SNS. |
| Moto Server | Emulação local de SNS, SQS e DLQ. |
| MassTransit | Abstração e gerenciamento da mensageria. |
| xUnit | Testes automatizados. |
| Swagger / OpenAPI | Documentação da API. |
| Docker | Containerização da aplicação. |
| Kubernetes | Orquestração da aplicação através da infraestrutura central. |

---

# ⚙️ Execução e infraestrutura

## Configuração da PaymentsAPI

Use variáveis de ambiente com `__` para sobrescrever as seções de [appsettings.json](src/FCG.Payments.Api/appsettings.json). Reinicie a aplicação após alterar o transporte. O [registro de serviços](src/FCG.Payments.Api/Messaging/PaymentsMessagingExtensions.cs) escolhe o publicador e o consumidor na inicialização.

| Modo | `RabbitMq__Enabled` | `AWS__Messaging__Enabled` | `AWS__Messaging__OrderPlacedConsumerEnabled` |
|---|---|---|---|
| RabbitMQ (padrão) | `true` | `false` | `false` |
| AWS com publicação SNS e consumo SQS | `false` | `true` | `true` |
| AWS somente com publicação SNS | `false` | `true` | `false` |
| Sem mensageria | `false` | `false` | `false` |

Habilitar RabbitMQ e AWS simultaneamente ou ativar o consumidor SQS com AWS desabilitada impede a inicialização. Sem mensageria, o host HTTP permanece disponível, sem consumidor, publicador ou dispatcher. A Outbox pendente permanece no banco. **Ativar somente SNS já permite despachar pendências.**

### Variáveis e padrões

Os valores de autenticação locais foram omitidos. Forneça segredos pelo ambiente de execução. Os tempos estão em segundos.

| Variável | Padrão | Uso |
|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Production` sem perfil ou sobrescrita | O perfil local e a demonstração usam `Development`. |
| `DemonstracaoLocal__Habilitada` | `false` | Aplica migrations no início apenas em `Development`. |
| `ConnectionStrings__PaymentsDatabase` | `localhost:5432`, banco `fcg_payments` | String Npgsql completa com autenticação do ambiente. |
| `PaymentSimulation__ApprovalLimit` | `100.00` | Decimal positivo com ponto. |
| `RabbitMq__Host` | `rabbitmq://localhost` | URI usada pelo MassTransit. |
| `RabbitMq__Username`, `RabbitMq__Password` | Valores locais de desenvolvimento omitidos | Substitua ambos para o broker do ambiente. |
| `AWS__Region` | `null` | Informe a região dos recursos ou configure a resolução pelo SDK. |
| `AWS__Messaging__OrderPlacedQueueUrl` | String vazia | URL absoluta HTTP(S) exigida com o consumidor ativo. |
| `AWS__Messaging__PaymentProcessedTopicArn` | String vazia | ARN do tópico SNS de saída exigido com AWS ativa. |
| `AWS__Messaging__WaitTimeSeconds` | `20` | Long polling SQS, 1 a 20. |
| `AWS__Messaging__VisibilityTimeoutSeconds` | `60` | Invisibilidade solicitada por recebimento, 1 a 43200. |
| `AWS__Messaging__SqsReceiveFailureDelaySeconds` | `5` | Pausa após falha de leitura, 1 a 86400. |
| `AWS__Messaging__SnsPublishTimeoutSeconds` | `30` | Prazo de publicação, 1 a 90. Reserva margem de 30 s no lease. |
| `PaymentOutbox__PollingIntervalSeconds` | `2` | Intervalo de consulta, 1 a 86400. |
| `PaymentOutbox__InitialRetrySeconds` | `1` | Primeiro atraso, entre 1 e o máximo. |
| `PaymentOutbox__MaxRetrySeconds` | `60` | Teto do backoff, até 86400. |

Consulte as [validações AWS](src/FCG.Payments.Api/Messaging/PaymentsAwsMessagingExtensions.cs) e as [constantes de lease e margem da Outbox](src/FCG.Payments.Infrastructure/Messaging/PaymentOutboxOptions.cs). O host RabbitMQ usa a URI completa. As chaves separadas `RabbitMq__Port`, `RabbitMq__VirtualHost` e `RabbitMq__UseTls` presentes no manifesto de demonstração não são lidas pelo registro atual.

### Executar a partir do código sem broker

Na raiz da solução, use o SDK .NET 8 ou compatível e um PostgreSQL local com banco dedicado e permissões para migrations. Em uma nova sessão PowerShell, defina `ConnectionStrings__PaymentsDatabase` com a conexão local antes de habilitar a demonstração. Verifique o banco de destino. O comando abaixo aplica migrations nesse banco.

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:DemonstracaoLocal__Habilitada = 'true'
$env:RabbitMq__Enabled = 'false'
$env:AWS__Messaging__Enabled = 'false'
$env:AWS__Messaging__OrderPlacedConsumerEnabled = 'false'
dotnet run --project src/FCG.Payments.Api --no-launch-profile -- --urls http://localhost:5180
```

Nesse exemplo, abra `http://localhost:5180/swagger`. Consulte `GET /health`, `GET /health/ready`, `GET /api/payments`, `GET /api/payment-attempts` e `GET /api/payment-outbox`. Swagger requer `Development`. Os endpoints de teste de mensagens também exigem RabbitMQ habilitado. Para testar o fluxo AWS localmente, use o laboratório abaixo em uma sessão separada.

### Infraestrutura para SNS/SQS

A PaymentsAPI usa os recursos fornecidos pelo ambiente. Para a integração prevista, obtenha a URL da fila e o ARN do tópico diretamente da infraestrutura. Configure a região e uma identidade reconhecida pelo AWS SDK para .NET v4.

1. Assine a fila SQS de pedidos da PaymentsAPI no tópico SNS de `OrderPlacedEvent` do produtor. Use `RawMessageDelivery=true` para que o corpo seja o JSON do evento.
2. Associe uma DLQ à fila de pedidos via `RedrivePolicy` com `deadLetterTargetArn` e `maxReceiveCount`. O laboratório usa 5 recebimentos, retenção de 4 dias na origem e 14 dias na DLQ. Esses parâmetros pertencem ao laboratório.
3. Disponibilize o tópico SNS de `PaymentProcessedEvent`. Para cada consumidor independente, use uma fila própria com assinatura de entrega direta para o contrato acima. Em tópico FIFO, o publicador usa `OrderId` como `MessageGroupId` e `EventId` como `MessageDeduplicationId`.

| Componente | Operação do SDK | Ação IAM e escopo |
|---|---|---|
| [Consumidor](src/FCG.Payments.Api/Messaging/SqsOrderPlacedConsumer.cs) | `ReceiveMessageAsync`, `DeleteMessageAsync` | `sqs:ReceiveMessage` e `sqs:DeleteMessage` na fila de pedidos |
| [Publicador](src/FCG.Payments.Api/Messaging/SnsPaymentProcessedEventPublisher.cs) | `PublishAsync` | `sns:Publish` no tópico de resultados |

Essas são as operações de mensageria da aplicação. A identidade da API não provisiona recursos nem administra a DLQ. Consulte as referências de [permissões SQS](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-api-permissions-reference.html) e [ações SNS](https://docs.aws.amazon.com/service-authorization/latest/reference/list_sns.html).

Separadamente, a política de cada fila assinante deve permitir `sqs:SendMessage` ao serviço `sns.amazonaws.com`, restringindo `aws:SourceArn` ao tópico correspondente. [Guia de assinatura SNS para SQS](https://docs.aws.amazon.com/sns/latest/dg/subscribe-sqs-queue-to-sns-topic.html).

### Transição coordenada e rollback

1. Homologue os contratos, assinaturas, permissões, deduplicação e recuperação com os serviços envolvidos. Registre as configurações e versões anteriores.
2. Pause a produção de pedidos. Drene a fila RabbitMQ e acompanhe mensagens em trânsito, a fila de erro, pagamentos pendentes, Outbox com `PublishedAt` nulo e filas dos consumidores. Reconcilie exceções antes da troca.
3. Pare todas as instâncias antigas. A Outbox usa o publicador ativo no momento do despacho. Uma pendência pode sair pelo novo transporte. Evite instâncias com transportes diferentes disputando o mesmo banco.
4. Prepare os consumidores de resultados, habilite SNS/SQS na PaymentsAPI e valide um pedido controlado até o consumo do resultado. Retome o produtor e monitore filas, DLQ, atrasos e duplicatas.
5. **Rollback** — pause novamente o produtor e suspenda os despachos antes de reconfigurar. Preserve filas, DLQ e banco. Reconcilie o que foi recebido, publicado e ainda está pendente nos dois transportes. Drene ou planeje replay controlado com os mesmos IDs. Restaure RabbitMQ de forma coordenada, valide o fluxo e só então retome a produção. Evite republicar em massa eventos já confirmados.

## Execução integrada da Fase 2

O PaymentsAPI não possui responsabilidade de provisionar toda a infraestrutura da plataforma.

A execução integrada é centralizada em outro repositório:

**[FCG-FIAP-Repo-Infra](https://github.com/FCG-FIAP-Cloud-Games/FCG-FIAP-Repo-Infra)**

Esse repositório é responsável por disponibilizar:

- PostgreSQL e os bancos de dados dos microsserviços.
- RabbitMQ e sua infraestrutura de mensageria.
- UsersAPI.
- CatalogAPI.
- PaymentsAPI.
- NotificationsAPI.
- Configurações compartilhadas e recursos de execução.

As opções abaixo usam as imagens da infraestrutura. Confira se a imagem selecionada contém as alterações da Fase 3 antes de testar SNS/SQS.

## 🐳 Docker Compose

A execução local integrada é realizada através do repositório de infraestrutura.

### 1. Clonar o repositório de infraestrutura

```bash
git clone https://github.com/FCG-FIAP-Cloud-Games/FCG-FIAP-Repo-Infra.git
```

### 2. Acessar a pasta do Docker Compose

```bash
cd FCG-FIAP-Repo-Infra/docker-compose
```

### 3. Configurar o ambiente

Configure o `.env` com as credenciais, parâmetros e tags das imagens utilizadas pela infraestrutura.

### 4. Inicializar a plataforma

```bash
docker compose up -d
```

Para verificar os containers:

```bash
docker compose ps -a
```

### 5. Acessar o PaymentsAPI

Com a porta padrão (`FCG_PAYMENTS_HTTP_PORT=5082`), o Swagger estará disponível em:

```text
http://localhost:5082/swagger
```

O endpoint de health check estará disponível em:

```text
http://localhost:5082/health
```

### 6. Consultar logs

```bash
docker compose logs -f paymentsapi
```

### Como funciona a inicialização do PaymentsAPI?

No ambiente de demonstração local, a infraestrutura configura:

```yaml
ASPNETCORE_ENVIRONMENT: Development
DemonstracaoLocal__Habilitada: "true"
ConnectionStrings__PaymentsDatabase: "Host=postgres;Port=5432;Database=<nome-do-banco>;Username=<usuario>;Password=<senha>"
RabbitMq__Host: "rabbitmq://rabbitmq"
```

O banco e o usuário são provisionados pela infraestrutura.

O próprio PaymentsAPI executa suas migrations antes de iniciar as operações HTTP e os consumidores RabbitMQ.

O histórico do Entity Framework Core evita a reaplicação de migrations já concluídas. Um lock de sessão do PostgreSQL serializa a preparação quando múltiplas instâncias tentam iniciar simultaneamente.

Essa funcionalidade é exclusiva do modo de demonstração local e deve permanecer desabilitada em produção, onde as migrations devem ser aplicadas por um processo controlado de implantação.

---

## ☸️ Kubernetes

A implantação Kubernetes também é centralizada no repositório de infraestrutura.

O PaymentsAPI possui seus próprios recursos Kubernetes, mas os manifests são mantidos no repositório central.

Localização:

```text
FCG-FIAP-Repo-Infra/
└── k8s/
    └── payments-api/
        └── payments-api-deployment.yml
```

O Deployment disponibiliza:

- Container do PaymentsAPI.
- Configuração de conexão com PostgreSQL.
- Configuração de conexão com RabbitMQ.
- ConfigMap e Secrets compartilhados.
- Readiness Probe.
- Liveness Probe.
- Service do tipo ClusterIP.

### Aplicar a infraestrutura

Na raiz do repositório de infraestrutura:

```bash
kubectl apply -k ./k8s/
```

### Verificar o PaymentsAPI

```bash
kubectl get pods -n fcg-demo
```

```bash
kubectl get deployment paymentsapi -n fcg-demo
```

### Consultar logs

```bash
kubectl logs -f deployment/paymentsapi -n fcg-demo
```

### Acessar o Swagger

Como o Service utiliza `ClusterIP`, utilize port-forward:

```bash
kubectl port-forward service/paymentsapi 5082:8080 -n fcg-demo
```

Acesse:

```text
http://localhost:5082/swagger
```

Para atualizar ou alterar o Deployment, consulte e modifique os manifests no repositório de infraestrutura.

---

# 🧪 Testes automatizados

Na raiz da solução, use o SDK .NET compatível com `net8.0` e o runtime .NET 8. Os [testes unitários](tests/FCG.Payments.UnitTests) exercitam domínio, processamento e persistência isolada. Os [testes de integração](tests/FCG.Payments.IntegrationTests) cobrem host, contratos, transportes e concorrência.

### Suíte convencional

```powershell
dotnet restore FCG.Payments.sln -m:1
dotnet build FCG.Payments.sln --no-restore -m:1
dotnet test FCG.Payments.sln --no-build -m:1
```

Sem `FCG_PAY06_PORT`, os nove casos PostgreSQL são ignorados explicitamente. Para executar somente uma categoria após o build, escolha um dos comandos.

```powershell
dotnet test tests/FCG.Payments.UnitTests --no-build -m:1
dotnet test tests/FCG.Payments.IntegrationTests --no-build -m:1
```

### Suíte completa com PostgreSQL real

Após o restore e o build acima, use PowerShell 7 no Windows e Docker Desktop Linux no contexto local `desktop-linux`. Os scripts podem baixar imagens públicas.

```powershell
.\tests\FCG.Payments.IntegrationTests\Run-PostgresTests.ps1
```

[Run-PostgresTests.ps1](tests/FCG.Payments.IntegrationTests/Run-PostgresTests.ps1) inicia PostgreSQL 16 temporário em loopback, prepara as variáveis, executa a solução com `--no-build`, verifica os TRX e encerra o contêiner. Recompile após alterações. A pasta de resultados é indicada na saída.

### Laboratório ponta a ponta com Moto Server

Com os mesmos pré-requisitos e após o restore, execute separadamente.

```powershell
.\tests\pay08\Pay08.ps1 Verify
```

[Pay08.ps1](tests/pay08/Pay08.ps1) publica o binário local e usa uma rede interna exclusiva, PostgreSQL, endpoints Moto e credenciais fictícias. Verifica aprovação, rejeição, duplicata, falha de publicação, retomada da Outbox após reinício e redrive automático para DLQ. `Verify` remove o projeto no final. Evite execuções simultâneas pela pasta de publicação compartilhada. Consulte o [guia do laboratório](tests/pay08/README.md) para inspeção e limpeza manual.

### Resultados registrados na PAY-09

| Verificação | Resultado |
|---|---|
| Unitários | 23 aprovados |
| Integração | 76 aprovados, incluindo 9 com PostgreSQL real |
| Suíte completa | **99 aprovados, zero falhas e zero ignorados** |
| Laboratório separado | **Aprovado** com Moto Server |

[Inventário e evidências da PAY-09](docs/PAY-09.md). A homologação na AWS real e a integração SNS/SQS com consumidores externos permanecem pendentes. O ensaio MassTransit da suíte utiliza transporte em memória.

---

## 🔗 Integração com outros serviços

O PaymentsAPI integra-se principalmente com:

| Microsserviço | Integração |
|---|---|
| CatalogAPI | Recebe pedidos para processamento e publica os resultados financeiros. |
| NotificationsAPI | Publica resultados para permitir o processamento de notificações. |
| RabbitMQ | Transporte padrão via MassTransit. |
| SNS/SQS | Transporte opcional da Fase 3. |

A integração ocorre através de contratos de eventos, evitando dependências diretas entre as implementações internas dos microsserviços.

Consulte o [guia de integração RabbitMQ da Fase 2](docs/INTEGRACAO-CATALOG-NOTIFICATIONS.md).

---

## 📈 Evolução do projeto

O PaymentsAPI estabelece a fundação do domínio financeiro da plataforma FIAP Cloud Games.

A arquitetura permite evoluir o processamento financeiro sem comprometer a independência dos demais microsserviços.

Possíveis evoluções incluem:

- Integração com gateways de pagamento reais.
- Ampliação dos mecanismos de conciliação financeira.
- Evolução das estratégias de processamento.
- Monitoramento e observabilidade distribuída.
- Aprimoramento dos mecanismos de recuperação de falhas.

Essas possibilidades representam oportunidades de evolução e não funcionalidades necessariamente disponíveis na implementação atual.

---

## 🎓 Contexto acadêmico

Projeto desenvolvido como parte do **Tech Challenge da Pós-Graduação em Arquitetura de Sistemas .NET da FIAP**.

O objetivo é aplicar conceitos de arquitetura de microsserviços, Clean Architecture, comunicação assíncrona, consistência distribuída, mensageria e containerização em um cenário prático de comércio digital.

---

**FCG.PaymentsAPI — FIAP Cloud Games**

*Processamento financeiro independente, comunicação orientada a eventos e consistência distribuída.*
