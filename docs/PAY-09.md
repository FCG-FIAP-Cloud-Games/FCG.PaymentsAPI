# PAY-09 | Revisão da suíte PaymentsAPI

Issue #83 · EP01-04 · 20/12/2026

**Parecer favorável à integração em ambiente controlado.** O ensaio cobre a API real, PostgreSQL e o percurso SNS/SQS no Moto. Os demais microsserviços não participaram. A homologação dos consumidores externos e da infraestrutura AWS continua pendente.

## Execução reproduzível

Na raiz de PaymentsAPI, com PowerShell 7, SDK .NET compatível com net8.0 e Docker Desktop Linux local no Windows, execute em sequência.

```powershell
dotnet restore FCG.Payments.sln -m:1
dotnet build FCG.Payments.sln --no-restore -m:1
.\tests\FCG.Payments.IntegrationTests\Run-PostgresTests.ps1
.\tests\pay08\Pay08.ps1 Verify
git diff --check
```

Restore concluído, build com zero avisos e erros, **99 aprovados de 99** (23 unitários e 76 de integração), zero falhas, zero ignorados. Verify saiu com código 0. O Git avisou sobre conversão futura de LF para CRLF e passou na verificação de espaços.

Os dois TRX locais estão em `tests/FCG.Payments.IntegrationTests/TestResults/75296ac87ee648b9aab968ba3b5ebd86/`, ignorados pelo Git. Cada execução cria outra pasta. O script confere os resultados individuais, a presença dos unitários e a quantidade de nomes distintos aprovados da classe PostgreSQL contra as declarações `[PostgresFact]`. Essa contagem pressupõe um atributo por linha e um caso por método. Se o padrão mudar, revise a conferência. O script usa `--no-build`, portanto compile antes.

## Inventário e matriz de cobertura

Contagens por classe nos TRX, incluindo as linhas de teorias. As primeiras seis classes pertencem a FCG.Payments.UnitTests e as demais a FCG.Payments.IntegrationTests.

| Classe | Casos | Requisitos verificados |
|---|---:|---|
| FoundationTests | 1 | Configuração do projeto de testes |
| PaymentTests | 7 | Criação pendente, transições, imutabilidade terminal, modelo financeiro, unicidade e idempotência por pedido |
| ProcessPaymentHandlerTests | 8 | Limite financeiro em 49,99, 100 e 100,01, pedido ausente, reprocessamento, tentativas, correlação e evento |
| OrderPlacedEventProcessorTests | 5 | Inbox e pagamento na mesma transação, evento repetido, pedido repetido, validação, rollback e reentrega |
| PaymentOutboxDispatcherTests | 1 | Indisponibilidade e nova publicação com mesmos IDs |
| PaymentListingServiceTests | 1 | Consulta de pagamentos, tentativas e Outbox |
| HealthEndpointTests | 1 | Resposta do endpoint de saúde |
| LocalDemonstrationConfigurationTests | 10 | Ativação explícita em desenvolvimento e rejeição de configurações inseguras ou inválidas |
| PaymentTransportCompatibilityTests | 2 | Approved e Rejected com publicador MassTransit, contrato independente, envelope, URN, tipo de conteúdo e IDs em memória |
| PostgresIdempotencyTests | 9 | PostgreSQL 16.15, três migrações, banco por teste, duplicatas divergentes, falha de exclusão SQS, corrida de inserções e decisões, restrições únicas, reserva ativa e expirada da Outbox |
| SqsOrderPlacedConsumerTests | 21 | JSON de entrada, validação, exclusão após decisão e Outbox, falha de escrita, retomada, recibos, interrupção de long polling, retentativa e registro condicional |
| SnsPaymentProcessedEventPublisherTests | 33 | Contrato JSON direto, FIFO, ARN, confirmação, cancelamento, timeout, retentativas de 1 a 60 s, seleção exclusiva RabbitMQ/SNS e transporte desabilitado |
| PAY-08 Verify | Separado | Fluxo assíncrono, duplicata, falha de publicação, reinicialização, recuperação e redrive automático para DLQ |

## Lacunas e contratos

- O caminho camelCase do teste SQS dependia do mesmo DTO nas duas pontas. Agora usa o literal independente `RawOrder` em [SqsOrderPlacedConsumerTests.cs](../tests/FCG.Payments.IntegrationTests/SqsOrderPlacedConsumerTests.cs), com versão 1, instante ISO 8601 com deslocamento e preço numérico 100.0001. Confere IDs, valor e moeda persistidos. O caso PascalCase permanece.
- A partir desse pedido válido, cinco novos casos isolam EventId vazio, CorrelationId vazio, versão zero, data em formato local e preço booleano. Cada caso exige ausência de exclusão SQS e de registros em Inbox, Payments e Outbox. A entrada aceita versões positivas e usa as opções Web do System.Text.Json, que toleram números entre aspas. Não se presume rejeição de toda variação do JSON canônico.
- [O teste SNS](../tests/FCG.Payments.IntegrationTests/SnsPaymentProcessedEventPublisherTests.cs) já examinava a mensagem com JsonDocument, os 11 nomes e tipos, os dois status e decimais até 99999999999999.9999. A versão esperada agora é explicitamente 1 e a data precisa indicar o fuso. O laboratório também verifica versão inteira, UUIDs não vazios e data com fuso antes das conversões do PowerShell. A lista exata de campos exclui o envelope MassTransit.
- A medição do atraso SQS agora começa na falha e termina na chamada seguinte. Antes incluía inicialização e processamento, o que podia mascarar a ausência da espera. O script PostgreSQL agora falha se houver resultados ignorados ou cobertura PostgreSQL incompleta nos TRX.

Exemplo independente de PaymentProcessedEvent para o pedido de `RawOrder`. Os identificadores de pagamento e saída e o horário são ilustrativos.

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

## Evidências do [laboratório PAY-08](../tests/pay08/README.md)

Projeto `pay08bb755f43c2924e7daa5c46dd82978b26`. Dois pagamentos, duas tentativas financeiras, duas entradas de Inbox e duas de Outbox. A duplicata gerou DuplicateEvent. O tópico ausente deixou o evento aprovado com uma tentativa e PublishedAt nulo. Após restaurar o tópico e reiniciar a API, o mesmo EventId foi confirmado no segundo despacho.

| Resultado | EventId de saída | CorrelationId | Despachos |
|---|---|---|---:|
| Approved | 19a39606-c994-4309-ae11-62b1229aacab | 66c24da4-2514-5bfb-b3e1-a660f75c45f3 | 2 |
| Rejected | c8d1afc4-fe12-420c-9d14-c6b022d25a6d | b036b1f7-ecb7-5861-a6f8-c66589922139 | 1 |

O evento inválido `e04e4918-9af3-5035-9877-b91da1589068` chegou à DLQ após cinco recebimentos registrados pela API. Só a API lê a origem. O verificador compara IDs, atributos de redrive, mensagens entregues, banco e logs.

O Compose usa rede interna exclusiva com rótulo verificado, sem portas publicadas, endpoints Moto fixos, credenciais fictícias, metadados desativados e sem montagem de perfis AWS. O PostgreSQL da suíte usa porta aleatória em loopback e senha temporária. Verify executa a limpeza no finally, agora incluindo volumes e imprimindo PASS só após a remoção. A consulta posterior ao Docker confirmou a remoção dos contêineres temporários e da rede. Start manual exige Stop. Um Verify com projeto fornecido foi recusado com código 1. Falhas de comandos Compose também propagam exceção.

## Riscos e CI

- Nenhum caso descoberto ficou sem execução. Fora do script, sem FCG_PAY06_PORT, os nove PostgreSQL são ignorados explicitamente. O laboratório é independente do dotnet test.
- A reserva expirada pode produzir duas publicações com o mesmo EventId. Consumidores devem deduplicar por esse ID. A recuperação de certas corridas depende de reentrega após violação de unicidade.
- A suíte usa barreiras e relógios simulados, mas ainda há espera real de 1 s no SQS e no timeout SNS. O laboratório depende de logs, visibilidade de 3 s, janela de 50 s e leitura em lote das filas. Carga alta ou recebimento parcial podem causar falha intermitente. Evite publicações simultâneas na pasta compartilhada bin/Pay08. Uma execução bem-sucedida não mede a frequência de instabilidade.
- Não foram exercitados broker RabbitMQ real, bindings, IAM, políticas AWS, retenção prolongada, replay manual da DLQ ou comunicação com CatalogAPI e NotificationsAPI reais. O teste MassTransit existente foi preservado.
- Não foi encontrada definição local de CI nos caminhos convencionais deste repositório. A cobertura de uma pipeline externa permanece desconhecida. Recomenda-se executar os comandos acima em agente compatível com o contexto desktop-linux, arquivar os TRX e logs e exigir sucesso dos dois scripts. Um agente Linux precisará adaptar a validação do Docker local. Nenhuma pipeline foi alterada.
