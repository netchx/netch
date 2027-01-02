#pragma once
#ifndef EVENTHANDLER_H
#define EVENTHANDLER_H
#include "Based.h"
#include "SocksHelper.h"

#include "ConnectionTracker.h"

struct ProcessInfo
{
	wstring name;
	DWORD parentId = 0;
	// Creation time (FILETIME ticks) detects a recycled parent PID.
	ULONGLONG createTime = 0;
	bool parentLoaded = false;
	bool exited = false;
};

struct ProcessDecision
{
	ProcessInfo info;
	bool bypass = false;
	bool handle = false;
	string matchedRule;
	string ruleSource;
	string parentName;
	bool lookupPending = false;
	ProcessRouteMatches routes;
};

ProcessDecision ClassifyProcessRules(const ProcessInfo& info, bool parentEnabled,
	const function<ProcessInfo(DWORD)>& loadParent);

bool eh_init(InitError& error);
void eh_free();
void eh_clearProcessCache();
bool eh_closeUdpFlow(ENDPOINT_ID id, uint32_t modeId);
void eh_closeAllUdpFlows();

void threadStart();
void threadEnd();
void tcpConnectRequest(ENDPOINT_ID id, PNF_TCP_CONN_INFO info);
void tcpConnected(ENDPOINT_ID id, PNF_TCP_CONN_INFO info);
void tcpCanSend(ENDPOINT_ID id);
void tcpSend(ENDPOINT_ID id, const char* buffer, int length);
void tcpCanReceive(ENDPOINT_ID id);
void tcpReceive(ENDPOINT_ID id, const char* buffer, int length);
void tcpClosed(ENDPOINT_ID id, PNF_TCP_CONN_INFO info);
void udpCreated(ENDPOINT_ID id, PNF_UDP_CONN_INFO info);
void udpConnectRequest(ENDPOINT_ID id, PNF_UDP_CONN_REQUEST info);
void udpCanSend(ENDPOINT_ID id);
void udpSend(ENDPOINT_ID id, const unsigned char* target, const char* buffer, int length, PNF_UDP_OPTIONS options);
void udpCanReceive(ENDPOINT_ID id);
void udpReceive(ENDPOINT_ID id, const unsigned char* target, const char* buffer, int length, PNF_UDP_OPTIONS options);
void udpClosed(ENDPOINT_ID id, PNF_UDP_CONN_INFO info);

#endif
