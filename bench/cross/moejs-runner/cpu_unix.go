//go:build !windows

package main

import (
	"syscall"
	"time"
)

// cpuTime is the process's user+system CPU time: unlike wall time it does not grow when the machine is oversubscribed.
func cpuTime() time.Duration {
	var ru syscall.Rusage
	_ = syscall.Getrusage(syscall.RUSAGE_SELF, &ru)
	return time.Duration(ru.Utime.Nano() + ru.Stime.Nano())
}
