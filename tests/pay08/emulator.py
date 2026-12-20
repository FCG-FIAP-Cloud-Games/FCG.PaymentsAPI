"""Runs only in the PAY-08 Moto container. No default clients or external endpoints."""
import json
import os
import sys
import time
import uuid
from datetime import datetime

import boto3
from botocore.config import Config

ENDPOINT = "http://moto:5000"
ACCOUNT = "123456789012"
REGION = "us-east-1"
ORDER = "OrderPlacedEvent"
RESULT = "PaymentProcessedEvent"
SOURCE, DLQ, RESULTS = "pay08-orders", "pay08-orders-dlq", "pay08-results"
BASE = f"{ENDPOINT}/{ACCOUNT}/"
TOPIC = f"arn:aws:sns:{REGION}:{ACCOUNT}:"
if any(os.environ.get(k) != ENDPOINT for k in ("AWS_ENDPOINT_URL", "AWS_ENDPOINT_URL_SNS", "AWS_ENDPOINT_URL_SQS")):
    raise SystemExit("Local Moto endpoints required")


def client(service):
    return boto3.client(service, endpoint_url=ENDPOINT, region_name=REGION,
                        aws_access_key_id="testing", aws_secret_access_key="testing",
                        config=Config(proxies={}, read_timeout=5, connect_timeout=2))


sns, sqs = client("sns"), client("sqs")


def check(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def attributes(name):
    return sqs.get_queue_attributes(QueueUrl=BASE + name, AttributeNames=["All"])["Attributes"]


def queue(name, retention, policy=None):
    attrs = {"VisibilityTimeout": "3", "MessageRetentionPeriod": str(retention)}
    if policy:
        attrs["RedrivePolicy"] = json.dumps(policy)
    url = sqs.create_queue(QueueName=name, Attributes=attrs)["QueueUrl"]
    check(url == BASE + name, f"Unexpected queue endpoint: {url}")
    actual = attributes(name)
    check(int(actual["MessageRetentionPeriod"]) == retention and actual["VisibilityTimeout"] == "3", name)
    if policy:
        saved = json.loads(actual["RedrivePolicy"])
        check(saved["deadLetterTargetArn"] == policy["deadLetterTargetArn"] and
              int(saved["maxReceiveCount"]) == 5, "Redrive configuration mismatch")
    return actual["QueueArn"]


def subscribe(topic, name):
    arn = sns.create_topic(Name=topic)["TopicArn"]
    check(arn == TOPIC + topic, "Unexpected topic")
    sub = sns.subscribe(TopicArn=arn, Protocol="sqs", Endpoint=attributes(name)["QueueArn"],
                        Attributes={"RawMessageDelivery": "true"})["SubscriptionArn"]
    attrs = sns.get_subscription_attributes(SubscriptionArn=sub)["Attributes"]
    check(attrs["RawMessageDelivery"] == "true", "Raw delivery disabled")
    return sub


def provision():
    target = queue(DLQ, 1209600)
    queue(SOURCE, 345600, {"deadLetterTargetArn": target, "maxReceiveCount": 5})
    queue(RESULTS, 345600)
    return {ORDER: subscribe(ORDER, SOURCE), RESULT: subscribe(RESULT, RESULTS),
            "redrive": json.loads(attributes(SOURCE)["RedrivePolicy"])}


def send(kind, tag):
    def identifier(field):
        return str(uuid.uuid5(uuid.NAMESPACE_URL, f"pay08/{tag}/{kind}/{field}"))

    event = {field: identifier(field) for field in ("eventId", "correlationId", "orderId", "gameId", "userId")}
    event.update(version=1, occurredAt="2026-10-18T15:30:00+00:00", currency="BRL",
                 price={"approved": 49.1234, "rejected": 149.99, "invalid": 0}[kind])
    sns.publish(TopicArn=TOPIC + ORDER, Message=json.dumps(event))
    return event


def peek(name):
    # No reads of SOURCE: only the PaymentsAPI may increment its receive count.
    check(name in (RESULTS, DLQ), "Only results and DLQ can be inspected")
    response = sqs.receive_message(QueueUrl=BASE + name, MaxNumberOfMessages=10,
                                   VisibilityTimeout=1, WaitTimeSeconds=1)
    return [json.loads(m["Body"]) for m in response.get("Messages", [])]


def inspect():
    return {name: {k: v for k, v in attributes(name).items()
                   if k.startswith("ApproximateNumber") or k in ("RedrivePolicy", "MessageRetentionPeriod", "VisibilityTimeout")}
            for name in (SOURCE, DLQ, RESULTS)}


def verify():
    deadline = time.monotonic() + 50
    while time.monotonic() < deadline:
        stats = inspect()
        if (int(stats[DLQ]["ApproximateNumberOfMessages"]) >= 1 and
                int(stats[RESULTS]["ApproximateNumberOfMessages"]) >= 2 and
                all(int(stats[SOURCE][k]) == 0 for k in ("ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible"))):
            break
        time.sleep(1)
    else:
        raise RuntimeError(f"Automatic delivery/redrive not observed: {stats}")
    results, invalid = peek(RESULTS), peek(DLQ)
    keys = set("eventId correlationId occurredAt version paymentId orderId userId gameId amount currency status".split())
    check(len(results) == 2 and all(set(r) == keys for r in results), "Expected two raw camelCase results")
    check(all(type(r["amount"]) in (float, int) for r in results), "Expected numeric amounts")
    for result in results:
        check(type(result["version"]) is int and result["version"] == 1, "Expected integer version 1")
        for field in ("eventId", "correlationId", "paymentId", "orderId", "gameId", "userId"):
            check(uuid.UUID(result[field]).int != 0, f"Expected nonempty UUID for {field}")
        timestamp = result["occurredAt"]
        check("T" in timestamp and datetime.fromisoformat(timestamp.replace("Z", "+00:00")).tzinfo is not None,
              "Expected ISO 8601 timestamp with offset")
    check(len(invalid) == 1 and invalid[0]["price"] == 0, "Expected one invalid raw event in DLQ")
    return {"results": results, "invalid": invalid[0], "queues": stats}


def main(action, *args):
    if action == "provision":
        return provision()
    if action == "send":
        return send(*args)
    if action == "interrupt":
        sns.delete_topic(TopicArn=TOPIC + RESULT)
        return {"missing": RESULT}
    if action == "restore":
        return {"restored": subscribe(RESULT, RESULTS)}
    if action == "verify":
        return verify()
    if action == "inspect":
        return {"queues": inspect(), "results": peek(RESULTS), "dlq": peek(DLQ)}
    raise ValueError(action)


print(json.dumps(main(*sys.argv[1:])))
