#!/usr/bin/env perl
# Record who sends the first SIGHUP to a process group.
#
#   perl scripts/record-sighup.pl <process group> <record file> <stop pipe> > <ready pipe>
#
# scripts/ci-halves.sh runs this beside its halves (FSHW-80). It joins <process group>, prints
# `ready` and closes stdout once a SIGHUP would be recorded, and on the first SIGHUP writes two
# lines to <record file>: the sender's pid, then a phrase naming the sender. It ends when a line is
# written to <stop pipe>, or when its parent is gone.
#
# Stop it through the pipe, not by a signal, when the record matters (FSHW-143). macOS keeps one
# sender per process, not per signal: a second signal that arrives while the SIGHUP is pending
# replaces the sender this script is told. A SIGHUP pending when the pipe is written is handled
# before this script can read the pipe. SIGTERM still ends it, after a lookup in progress.
#
# Perl, because only a handler installed with SA_SIGINFO is told the sender, and neither bash nor
# Python's signal module exposes that on macOS. POSIX::SigAction does, when the handler is not
# deferred (`safe` left off), and perl is on macOS and on the CI image already.
use strict;
use warnings;
use POSIX ();

my ($group, $record, $stop_pipe) = @ARGV;
my $parent = getppid();

# Refused when the group belongs to another session or is gone: nothing to record from here.
POSIX::setpgid(0, $group) or die "record-sighup: cannot join process group $group: $!\n";

sub describe {
    my ($pid) = @_;
    return "the kernel (pid 0), as when a terminal closes" if $pid == 0;
    my $line = `ps -ww -o stat=,command= -p $pid`;
    # A zombie has exited too; its parent just has not collected it.
    return "pid $pid, which had already exited" if $line !~ /^\s*([^Z\s]\S*)\s+(\S.*)/;
    return "pid $pid: $2";
}

sub hung_up {
    my ($signal, $info) = @_;
    $SIG{HUP} = 'IGNORE';    # only the first; `ps` inherits it
    my $pid = $info->{pid};
    my $sender = describe($pid);
    open(my $out, '>', $record) or die "record-sighup: $record: $!\n";
    print $out "$pid\n$sender\n";
    close($out);
}

$SIG{TERM} = sub { exit 0 };
POSIX::sigaction(
    POSIX::SIGHUP(),
    POSIX::SigAction->new(\&hung_up, POSIX::SigSet->new(POSIX::SIGTERM()), POSIX::SA_SIGINFO())
) or die "record-sighup: sigaction: $!\n";

# Opened for writing too, so that it opens before the other end does.
open(my $stop, '+<', $stop_pipe) or die "record-sighup: $stop_pipe: $!\n";
my $stop_bits = '';
vec($stop_bits, fileno($stop), 1) = 1;

$| = 1;
print "ready\n";
close(STDOUT);
open(STDOUT, '>', '/dev/null');

while (getppid() == $parent) {
    last if select(my $readable = $stop_bits, undef, undef, 0.5) > 0;
}
